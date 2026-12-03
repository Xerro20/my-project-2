// NQ Pro Entrée/Sortie — moteur de signaux et de backtest.
// Code pur C# (aucune dépendance ATAS) : testable hors plateforme.
// Le moteur ne passe AUCUN ordre : il simule les trades sur l'historique.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace NqTrading.Engine
{
    public enum Side { Long = 1, Short = -1 }

    public enum SetupKind { VwapPullback, OpeningRangeBreakout, LevelSweep }

    public enum ExitReason { Stop, Target, Breakeven, TrendExit, SessionEnd }

    /// <summary>Barre OHLC + order flow. Time = heure d'ouverture en UTC.</summary>
    public struct Bar
    {
        public DateTime TimeUtc;
        public decimal Open, High, Low, Close, Volume, Delta;
    }

    public sealed class EngineSettings
    {
        // Session (heure de New York)
        public TimeSpan RthStart = new(9, 30, 0);
        public TimeSpan OpeningRangeEnd = new(9, 45, 0);
        public TimeSpan LastEntry = new(12, 0, 0);   // optimisé : matinée seulement
        public TimeSpan Flatten = new(15, 55, 0);
        public TimeSpan SessionEnd = new(16, 0, 0); // fin de la séance analysée (US RTH par défaut ; Londres : 3:00 → 9:30 ET)

        // Tendance
        public int EmaFast = 9;
        public int EmaSlow = 21;
        public int AtrPeriod = 14;
        public int VolumeAvgPeriod = 20;

        // Setups
        public bool UseVwapPullback = true;
        public bool UseOpeningRange = false; // ORB NQ : échec hors échantillon (QuantConnect 2015-2019) → désactivé par défaut
        public bool UseLevelSweep = true;          // balayage haut/bas veille ou overnight puis rejet
        public int SweepMinTicks = 2;
        public bool AllowLong = true;
        public bool AllowShort = true;
        public int TouchToleranceTicks = 4;
        public decimal MinDeltaRatio = 0.0m;       // optimisé : le filtre delta n'apportait rien     // |delta| / volume minimum dans le sens du trade
        public decimal MinRelativeVolume = 0.8m;  // volume / moyenne
        public decimal MaxVwapDistanceAtr = 1.5m; // évite d'acheter trop loin de la VWAP

        // Risque
        public int StopBufferTicks = 2;
        public int MinStopTicks = 12;   // 3 points NQ
        public int MaxStopTicks = 400;  // plafond absolu (100 points NQ)
        public decimal StopMinAtr = 0.5m; // stop au moins 0,5 ATR (évite d'être sorti par le bruit)
        public decimal StopMaxAtr = 2.0m; // au-delà de 2 ATR de risque, le signal est ignoré
        public decimal TargetR = 2.0m;
        public bool MoveToBreakevenAt1R = false;
        public bool TrendExitOnEmaSlow = true;
        public int MaxTradesPerDay = 6;
        public int MaxLossesPerDay = 3;

        // Coûts (NQ : tick 0,25 = 5 $ ; MNQ : 0,50 $)
        public decimal TickSize = 0.25m;
        public decimal TickValue = 5m;
        public int Contracts = 1;
        public decimal CommissionPerContractRoundTrip = 4.0m;
        public int SlippageTicksPerSide = 1;

        public string TimeZoneId = "America/New_York";
    }

    public sealed class Trade
    {
        public int Id;
        public Side Side;
        public SetupKind Setup;
        public int SignalBar, EntryBar, ExitBar;
        public DateTime EntryTimeNy, ExitTimeNy;
        public decimal Entry, InitialStop, Stop, Target, Exit;
        public ExitReason Reason;
        public decimal RiskTicks;
        public decimal PnlTicks => ((Exit - Entry) * (int)Side) / TickSizeRef;
        public decimal PnlDollars;  // net de frais et slippage
        public decimal R => RiskTicks == 0 ? 0 : PnlTicksNet / RiskTicks;
        public decimal PnlTicksNet;
        internal decimal TickSizeRef;
        public bool IsOpen => ExitBar < 0;
    }

    public sealed class Signal
    {
        public int Bar;
        public Side Side;
        public SetupKind Setup;
        public decimal Stop, Target, EntryRef;
    }

    public sealed class BacktestStats
    {
        public int Trades, Wins, Losses, Scratches, Longs, Shorts, LongWins, ShortWins;
        public decimal NetPnl, GrossProfit, GrossLoss, MaxDrawdown, BestTrade, WorstTrade;
        public decimal AvgWin, AvgLoss, Expectancy, ExpectancyR, AvgR, ProfitFactor, WinRate;
        public int MaxConsecutiveLosses, Days;
        public decimal AvgBarsInTrade, SharpePerTrade;
        public DateTime? From, To;
    }

    /// <summary>
    /// Moteur incrémental : on lui pousse les barres CLÔTURÉES dans l'ordre (ProcessClosedBar).
    /// Signal à la clôture d'une barre, entrée simulée à l'ouverture de la barre suivante.
    /// Si stop et objectif sont touchés dans la même barre, on compte le stop (hypothèse prudente).
    /// </summary>
    public sealed class NqEngine
    {
        private readonly EngineSettings _s;
        private readonly TimeZoneInfo _tz;
        private readonly List<Bar> _bars = new();
        public readonly List<decimal> Vwap = new(), EmaFast = new(), EmaSlow = new(), Atr = new();
        public readonly List<decimal> OrHigh = new(), OrLow = new();
        public readonly List<Trade> Trades = new();
        public readonly List<Signal> Signals = new();

        // État de session
        private DateTime _sessionDate = DateTime.MinValue;
        private decimal _cumPv, _cumVol;
        private decimal _orH, _orL;
        private bool _orDone, _orbLongUsed, _orbShortUsed;
        private int _tradesToday, _lossesToday;
        // Niveaux de référence : RTH veille, overnight (16:00 → 9:30 ET)
        private decimal _dayH = decimal.MinValue, _dayL = decimal.MaxValue, _prevH, _prevL;
        private decimal _onH = decimal.MinValue, _onL = decimal.MaxValue, _onLevelH, _onLevelL;
        private bool _onStarted;
        private readonly HashSet<string> _usedLevels = new();
        public readonly List<decimal> PrevDayHigh = new(), PrevDayLow = new(), OnHigh = new(), OnLow = new();
        private Signal _pending;
        private Trade _open;
        private decimal _volSum;
        private readonly Queue<decimal> _volWindow = new();

        public NqEngine(EngineSettings s)
        {
            _s = s;
            _tz = ResolveTz(s.TimeZoneId);
        }

        public EngineSettings Settings => _s;
        public int Count => _bars.Count;
        public Trade OpenTrade => _open;
        public Signal PendingSignal => _pending;
        public Bar this[int i] => _bars[i];

        public static TimeZoneInfo ResolveTz(string id)
        {
            foreach (var candidate in new[] { id, "America/New_York", "Eastern Standard Time" })
            {
                try { return TimeZoneInfo.FindSystemTimeZoneById(candidate); } catch { }
            }
            return TimeZoneInfo.Utc;
        }

        public DateTime ToNy(DateTime utc) =>
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Unspecified), _tz);

        public void ProcessClosedBar(Bar b)
        {
            int i = _bars.Count;
            _bars.Add(b);
            var ny = ToNy(b.TimeUtc);
            var tod = ny.TimeOfDay;
            bool inRth = tod >= _s.RthStart && tod < _s.SessionEnd;

            // --- Nouvelle séance RTH : reset VWAP / OR / compteurs
            if (inRth && ny.Date != _sessionDate)
            {
                _sessionDate = ny.Date;
                if (_dayH != decimal.MinValue) { _prevH = _dayH; _prevL = _dayL; }
                _dayH = decimal.MinValue; _dayL = decimal.MaxValue;
                if (_onStarted) { _onLevelH = _onH; _onLevelL = _onL; }
                _onStarted = false; _usedLevels.Clear();
                _cumPv = _cumVol = 0;
                _orH = decimal.MinValue; _orL = decimal.MaxValue;
                _orDone = false; _orbLongUsed = _orbShortUsed = false;
                _tradesToday = _lossesToday = 0;
            }

            // --- Niveaux
            if (inRth) { _dayH = Math.Max(_dayH, b.High); _dayL = Math.Min(_dayL, b.Low); }
            else
            {
                if (!_onStarted) { _onStarted = true; _onH = b.High; _onL = b.Low; }
                else if (_onStarted) { _onH = Math.Max(_onH, b.High); _onL = Math.Min(_onL, b.Low); }
            }
            PrevDayHigh.Add(_prevH); PrevDayLow.Add(_prevL); OnHigh.Add(_onLevelH); OnLow.Add(_onLevelL);

            // --- Indicateurs
            decimal typical = (b.High + b.Low + b.Close) / 3m;
            if (inRth) { _cumPv += typical * b.Volume; _cumVol += b.Volume; }
            Vwap.Add(_cumVol > 0 ? _cumPv / _cumVol : (Vwap.Count > 0 ? Vwap[^1] : b.Close));
            EmaFast.Add(Ema(EmaFast, b.Close, _s.EmaFast));
            EmaSlow.Add(Ema(EmaSlow, b.Close, _s.EmaSlow));
            decimal tr = i == 0 ? b.High - b.Low
                : Math.Max(b.High - b.Low, Math.Max(Math.Abs(b.High - _bars[i - 1].Close), Math.Abs(b.Low - _bars[i - 1].Close)));
            Atr.Add(i == 0 ? tr : Atr[^1] + (tr - Atr[^1]) / _s.AtrPeriod);
            decimal avgVol = _volWindow.Count > 0 ? _volSum / _volWindow.Count : b.Volume;
            _volWindow.Enqueue(b.Volume); _volSum += b.Volume;
            if (_volWindow.Count > _s.VolumeAvgPeriod) _volSum -= _volWindow.Dequeue();

            if (inRth && tod < _s.OpeningRangeEnd)
            {
                _orH = Math.Max(_orH, b.High); _orL = Math.Min(_orL, b.Low);
            }
            else if (inRth && _orH != decimal.MinValue) _orDone = true;
            OrHigh.Add(inRth && _orH != decimal.MinValue ? _orH : 0);
            OrLow.Add(inRth && _orL != decimal.MaxValue ? _orL : 0);

            // --- 1) Entrée en attente : remplie à l'ouverture de cette barre
            if (_pending != null)
            {
                var p = _pending; _pending = null;
                if (_open == null && inRth && tod < _s.Flatten)
                    Enter(p, i, b, ny);
            }

            // --- 2) Gestion de la position sur cette barre
            if (_open != null) ManageOpen(i, b, ny, tod);

            // --- 3) Nouveau signal à la clôture
            if (_open == null && inRth && tod >= _s.RthStart && tod < _s.LastEntry
                && _tradesToday < _s.MaxTradesPerDay && _lossesToday < _s.MaxLossesPerDay && i >= _s.EmaSlow)
            {
                var sig = Evaluate(i, b, avgVol);
                if (sig != null) { _pending = sig; Signals.Add(sig); }
            }
        }

        private static decimal Ema(List<decimal> series, decimal v, int period)
        {
            if (series.Count == 0) return v;
            decimal k = 2m / (period + 1);
            return series[^1] + k * (v - series[^1]);
        }

        private Signal Evaluate(int i, Bar b, decimal avgVol)
        {
            decimal tick = _s.TickSize;
            decimal vwap = Vwap[i], ef = EmaFast[i], es = EmaSlow[i], atr = Atr[i];
            decimal vol = b.Volume <= 0 ? 1 : b.Volume;
            decimal deltaRatio = b.Delta / vol;
            bool relVolOk = avgVol <= 0 || b.Volume >= _s.MinRelativeVolume * avgVol;
            bool vwapRising = i > 0 && vwap >= Vwap[i - 1];
            bool vwapFalling = i > 0 && vwap <= Vwap[i - 1];
            bool notStretched = atr <= 0 || Math.Abs(b.Close - vwap) <= _s.MaxVwapDistanceAtr * atr;

            // Balayage d'un niveau clé puis rejet (faux break) avec delta dans le sens du retour
            if (_s.UseLevelSweep && i > 0 && ToNy(b.TimeUtc).TimeOfDay >= _s.RthStart.Add(TimeSpan.FromMinutes(5)))
            {
                decimal ext = _s.SweepMinTicks * tick;
                foreach (var (name, lvl) in new[] { ("PDH", _prevH), ("ONH", _onLevelH) })
                    if (_s.AllowShort && lvl > 0 && !_usedLevels.Contains(name) && b.High >= lvl + ext && b.Close < lvl
                        && b.Close < b.Open && -deltaRatio >= _s.MinDeltaRatio)
                    { _usedLevels.Add(name); var sg = Build(i, Side.Short, SetupKind.LevelSweep, b.High + _s.StopBufferTicks * tick, b.Close); if (sg != null) return sg; }
                foreach (var (name, lvl) in new[] { ("PDL", _prevL), ("ONL", _onLevelL) })
                    if (_s.AllowLong && lvl > 0 && !_usedLevels.Contains(name) && b.Low <= lvl - ext && b.Close > lvl
                        && b.Close > b.Open && deltaRatio >= _s.MinDeltaRatio)
                    { _usedLevels.Add(name); var sg = Build(i, Side.Long, SetupKind.LevelSweep, b.Low - _s.StopBufferTicks * tick, b.Close); if (sg != null) return sg; }
            }

            // ORB (prioritaire si actif)
            if (_s.UseOpeningRange && _orDone)
            {
                if (_s.AllowLong && !_orbLongUsed && b.Close > _orH && b.Open <= _orH + 4 * tick
                    && b.Close > vwap && deltaRatio >= _s.MinDeltaRatio && relVolOk)
                {
                    _orbLongUsed = true;
                    return Build(i, Side.Long, SetupKind.OpeningRangeBreakout, Math.Min(b.Low, _orH) - _s.StopBufferTicks * tick, b.Close);
                }
                if (_s.AllowShort && !_orbShortUsed && b.Close < _orL && b.Open >= _orL - 4 * tick
                    && b.Close < vwap && -deltaRatio >= _s.MinDeltaRatio && relVolOk)
                {
                    _orbShortUsed = true;
                    return Build(i, Side.Short, SetupKind.OpeningRangeBreakout, Math.Max(b.High, _orL) + _s.StopBufferTicks * tick, b.Close);
                }
            }

            if (_s.UseVwapPullback && _orDone)
            {
                decimal tol = _s.TouchToleranceTicks * tick;
                // Long : tendance haussière, repli sur EMA rapide ou VWAP, rejet + delta acheteur
                if (_s.AllowLong && b.Close > vwap && ef > es && vwapRising && notStretched
                    && (b.Low <= ef + tol || b.Low <= vwap + tol)
                    && b.Close > ef && b.Close > b.Open && deltaRatio >= _s.MinDeltaRatio && relVolOk)
                    return Build(i, Side.Long, SetupKind.VwapPullback, b.Low - _s.StopBufferTicks * tick, b.Close);

                if (_s.AllowShort && b.Close < vwap && ef < es && vwapFalling && notStretched
                    && (b.High >= ef - tol || b.High >= vwap - tol)
                    && b.Close < ef && b.Close < b.Open && -deltaRatio >= _s.MinDeltaRatio && relVolOk)
                    return Build(i, Side.Short, SetupKind.VwapPullback, b.High + _s.StopBufferTicks * tick, b.Close);
            }
            return null;
        }

        private Signal Build(int i, Side side, SetupKind setup, decimal rawStop, decimal refPrice)
        {
            decimal tick = _s.TickSize;
            decimal riskTicks = Math.Abs(refPrice - rawStop) / tick;
            decimal atrTicks = Atr[i] / tick;
            decimal maxTicks = Math.Min(_s.MaxStopTicks, atrTicks > 0 ? _s.StopMaxAtr * atrTicks : _s.MaxStopTicks);
            decimal minTicks = Math.Max(_s.MinStopTicks, _s.StopMinAtr * atrTicks);
            if (riskTicks > maxTicks) return null;          // structure trop loin : on passe
            if (riskTicks < minTicks) riskTicks = Math.Ceiling(minTicks); // stop minimum anti-bruit
            decimal stop = refPrice - (int)side * riskTicks * tick;
            decimal target = refPrice + (int)side * riskTicks * _s.TargetR * tick;
            return new Signal { Bar = i, Side = side, Setup = setup, Stop = RoundTick(stop), Target = RoundTick(target), EntryRef = refPrice };
        }

        private decimal RoundTick(decimal p) => Math.Round(p / _s.TickSize, MidpointRounding.AwayFromZero) * _s.TickSize;

        private void Enter(Signal p, int i, Bar b, DateTime ny)
        {
            decimal tick = _s.TickSize;
            decimal entry = b.Open + (int)p.Side * _s.SlippageTicksPerSide * tick;
            // Recalage stop/objectif sur le prix d'entrée réel (risque identique en ticks)
            decimal riskTicks = Math.Abs(p.EntryRef - p.Stop) / tick;
            // Gap au-delà du stop : on annule l'entrée
            if ((p.Side == Side.Long && b.Open <= p.Stop) || (p.Side == Side.Short && b.Open >= p.Stop)) return;
            var t = new Trade
            {
                Id = Trades.Count + 1, Side = p.Side, Setup = p.Setup, SignalBar = p.Bar, EntryBar = i, ExitBar = -1,
                EntryTimeNy = ny, Entry = entry, RiskTicks = riskTicks, TickSizeRef = tick,
                InitialStop = RoundTick(entry - (int)p.Side * riskTicks * tick),
                Target = RoundTick(entry + (int)p.Side * riskTicks * _s.TargetR * tick),
            };
            t.Stop = t.InitialStop;
            _open = t; Trades.Add(t); _tradesToday++;
        }

        private void ManageOpen(int i, Bar b, DateTime ny, TimeSpan tod)
        {
            var t = _open; decimal tick = _s.TickSize; int d = (int)t.Side;
            bool stopHit = t.Side == Side.Long ? b.Low <= t.Stop : b.High >= t.Stop;
            bool targetHit = t.Side == Side.Long ? b.High >= t.Target : b.Low <= t.Target;

            if (stopHit)
            {
                // gap à travers le stop : sortie à l'ouverture
                decimal px = (t.Side == Side.Long ? Math.Min(b.Open, t.Stop) : Math.Max(b.Open, t.Stop));
                Close(t, i, ny, px - d * _s.SlippageTicksPerSide * tick,
                    t.Stop == t.InitialStop ? ExitReason.Stop : ExitReason.Breakeven);
                return;
            }
            if (targetHit) { Close(t, i, ny, t.Target, ExitReason.Target); return; } // ordre limite : pas de slippage

            // Fin de barre : break-even, sortie de tendance, fin de séance
            decimal oneR = t.Entry + d * t.RiskTicks * tick;
            bool reached1R = t.Side == Side.Long ? b.High >= oneR : b.Low <= oneR;
            if (_s.MoveToBreakevenAt1R && t.Stop == t.InitialStop && reached1R)
                t.Stop = RoundTick(t.Entry + d * tick); // BE + 1 tick
            if (_s.TrendExitOnEmaSlow && i > t.EntryBar && d * (b.Close - EmaSlow[i]) < 0)
            { Close(t, i, ny, b.Close - d * _s.SlippageTicksPerSide * tick, ExitReason.TrendExit); return; }
            if (tod >= _s.Flatten || tod < _s.RthStart)
                Close(t, i, ny, b.Close - d * _s.SlippageTicksPerSide * tick, ExitReason.SessionEnd);
        }

        private void Close(Trade t, int i, DateTime ny, decimal px, ExitReason r)
        {
            t.Exit = px; t.ExitBar = i; t.ExitTimeNy = ny; t.Reason = r;
            decimal grossTicks = (t.Exit - t.Entry) * (int)t.Side / _s.TickSize;
            decimal fees = _s.CommissionPerContractRoundTrip * _s.Contracts;
            t.PnlDollars = grossTicks * _s.TickValue * _s.Contracts - fees;
            t.PnlTicksNet = _s.TickValue == 0 ? grossTicks : grossTicks - fees / (_s.TickValue * _s.Contracts);
            if (t.PnlDollars < 0) _lossesToday++;
            _open = null;
        }

        public BacktestStats ComputeStats()
        {
            var closed = Trades.Where(t => !t.IsOpen).ToList();
            var s = new BacktestStats { Trades = closed.Count };
            if (closed.Count == 0) return s;
            decimal eq = 0, peak = 0; int streak = 0;
            foreach (var t in closed)
            {
                eq += t.PnlDollars; peak = Math.Max(peak, eq); s.MaxDrawdown = Math.Max(s.MaxDrawdown, peak - eq);
                if (t.PnlDollars > 0) { s.Wins++; s.GrossProfit += t.PnlDollars; streak = 0; }
                else if (t.PnlDollars < 0) { s.Losses++; s.GrossLoss += -t.PnlDollars; streak++; s.MaxConsecutiveLosses = Math.Max(s.MaxConsecutiveLosses, streak); }
                else s.Scratches++;
                if (t.Side == Side.Long) { s.Longs++; if (t.PnlDollars > 0) s.LongWins++; }
                else { s.Shorts++; if (t.PnlDollars > 0) s.ShortWins++; }
            }
            s.NetPnl = eq;
            s.BestTrade = closed.Max(t => t.PnlDollars);
            s.WorstTrade = closed.Min(t => t.PnlDollars);
            s.WinRate = (decimal)s.Wins / s.Trades;
            s.AvgWin = s.Wins > 0 ? s.GrossProfit / s.Wins : 0;
            s.AvgLoss = s.Losses > 0 ? s.GrossLoss / s.Losses : 0;
            s.ProfitFactor = s.GrossLoss > 0 ? s.GrossProfit / s.GrossLoss : (s.GrossProfit > 0 ? 99m : 0);
            s.Expectancy = s.NetPnl / s.Trades;
            s.AvgR = closed.Average(t => t.R);
            s.ExpectancyR = s.AvgR;
            s.AvgBarsInTrade = (decimal)closed.Average(t => t.ExitBar - t.EntryBar + 1);
            double mean = (double)s.Expectancy;
            double sd = Math.Sqrt(closed.Sum(t => Math.Pow((double)t.PnlDollars - mean, 2)) / Math.Max(1, closed.Count - 1));
            s.SharpePerTrade = sd > 0 ? (decimal)(mean / sd) : 0;
            s.From = closed.First().EntryTimeNy; s.To = closed.Last().ExitTimeNy;
            s.Days = closed.Select(t => t.EntryTimeNy.Date).Distinct().Count();
            return s;
        }

        public string ExportCsv(string path)
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.AppendLine("id;side;setup;entry_time_ny;entry;stop;target;exit_time_ny;exit;reason;risk_ticks;pnl_usd;r");
            foreach (var t in Trades.Where(t => !t.IsOpen))
                sb.AppendLine(string.Join(";", t.Id, t.Side, t.Setup, t.EntryTimeNy.ToString("yyyy-MM-dd HH:mm", inv),
                    t.Entry.ToString(inv), t.InitialStop.ToString(inv), t.Target.ToString(inv),
                    t.ExitTimeNy.ToString("yyyy-MM-dd HH:mm", inv), t.Exit.ToString(inv), t.Reason,
                    t.RiskTicks.ToString("0.##", inv), t.PnlDollars.ToString("0.00", inv), t.R.ToString("0.00", inv)));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, sb.ToString());
            return path;
        }
    }
}
