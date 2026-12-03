// NQ Pro Entrée/Sortie + Backtest — indicateur ATAS X.
// Indicateur d'ANALYSE uniquement : il n'envoie aucun ordre (ni Sim ni Live).
using System;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using System.Globalization;
using System.IO;
using ATAS.Indicators;
using NqTrading.Engine;
using OFT.Rendering.Context;
using OFT.Rendering.Tools;

namespace NqTrading
{
    [DisplayName("NQ Pro Entrée/Sortie + Backtest")]
    [Category("NQ Trading")]
    public partial class NqProEntryExit : Indicator
    {
        private const string GSession = "1. Séance (heure New York)";
        private const string GSetups = "2. Setups";
        private const string GRisk = "3. Risque / sorties";
        private const string GCosts = "4. Coûts backtest";
        private const string GView = "5. Affichage";

        private protected readonly EngineSettings _cfg = new();

        /// <summary>Appelé après le traitement de chaque barre clôturée (utilisé par le bot).</summary>
        private protected virtual void OnClosedBar(NqEngine eng, int b, IndicatorCandle c) { }
        private NqEngine _engine;
        private int _lastClosed = -1;
        private int _lastAlertBar = -1;
        private string _csvPath = "";
        private bool _barsExported;

        private readonly ValueDataSeries _vwap = new("vwap", "VWAP RTH") { Color = Color.FromArgb(255, 255, 196, 0), Width = 2 };
        private readonly ValueDataSeries _emaF = new("emaf", "EMA rapide") { Color = Color.FromArgb(255, 0, 200, 255), Width = 2 };
        private readonly ValueDataSeries _emaS = new("emas", "EMA lente") { Color = Color.FromArgb(255, 180, 100, 255), Width = 2 };
        private readonly ValueDataSeries _buy = new("buy", "Entrée achat") { VisualType = VisualMode.UpArrow, Color = Color.Lime, Width = 3 };
        private readonly ValueDataSeries _sell = new("sell", "Entrée vente") { VisualType = VisualMode.DownArrow, Color = Color.Red, Width = 3 };
        private readonly ValueDataSeries _exitWin = new("xwin", "Sortie gagnante") { VisualType = VisualMode.Dots, Color = Color.LimeGreen, Width = 6 };
        private readonly ValueDataSeries _exitLoss = new("xloss", "Sortie perdante") { VisualType = VisualMode.Dots, Color = Color.OrangeRed, Width = 6 };
        private readonly ValueDataSeries _stop = new("stop", "Stop actif") { VisualType = VisualMode.Hide, Color = Color.Red, Width = 2 };
        private readonly ValueDataSeries _target = new("target", "Objectif actif") { VisualType = VisualMode.Hide, Color = Color.DeepSkyBlue, Width = 2 };
        private readonly ValueDataSeries _orH = new("orh", "Opening range haut") { VisualType = VisualMode.Hash, Color = Color.Gray, Width = 1 };
        private readonly ValueDataSeries _orL = new("orl", "Opening range bas") { VisualType = VisualMode.Hash, Color = Color.Gray, Width = 1 };

        private readonly ValueDataSeries _pdh = new("pdh", "Haut veille (RTH)") { VisualType = VisualMode.Hash, Color = Color.FromArgb(255, 220, 80, 80), Width = 1 };
        private readonly ValueDataSeries _pdl = new("pdl", "Bas veille (RTH)") { VisualType = VisualMode.Hash, Color = Color.FromArgb(255, 80, 200, 120), Width = 1 };
        private readonly ValueDataSeries _onh = new("onh", "Haut overnight") { VisualType = VisualMode.Hash, Color = Color.FromArgb(255, 255, 140, 60), Width = 1 };
        private readonly ValueDataSeries _onl = new("onl", "Bas overnight") { VisualType = VisualMode.Hash, Color = Color.FromArgb(255, 60, 170, 255), Width = 1 };

        private readonly RenderFont _font = new("Consolas", 10);
        private readonly RenderFont _fontBold = new("Consolas", 11, FontStyle.Bold);

        public NqProEntryExit() : base(true)
        {
            DenyToChangePanel = true;
            Panel = IndicatorDataProvider.CandlesPanel;
            EnableCustomDrawing = true;
            DrawAbovePrice = true;
            SubscribeToDrawingEvents(DrawingLayouts.Final);

            DataSeries[0] = _vwap;
            DataSeries.Add(_emaF); DataSeries.Add(_emaS);
            DataSeries.Add(_buy); DataSeries.Add(_sell);
            DataSeries.Add(_exitWin); DataSeries.Add(_exitLoss);
            DataSeries.Add(_stop); DataSeries.Add(_target);
            DataSeries.Add(_orH); DataSeries.Add(_orL);
            DataSeries.Add(_pdh); DataSeries.Add(_pdl); DataSeries.Add(_onh); DataSeries.Add(_onl);
        }

        #region Paramètres

        [Display(Name = "Début RTH", GroupName = GSession, Order = 10)]
        public TimeSpan RthStart { get => _cfg.RthStart; set { _cfg.RthStart = value; RecalculateValues(); } }

        [Display(Name = "Fin opening range", GroupName = GSession, Order = 20)]
        public TimeSpan OrEnd { get => _cfg.OpeningRangeEnd; set { _cfg.OpeningRangeEnd = value; RecalculateValues(); } }

        [Display(Name = "Dernière entrée", GroupName = GSession, Order = 30)]
        public TimeSpan LastEntry { get => _cfg.LastEntry; set { _cfg.LastEntry = value; RecalculateValues(); } }

        [Display(Name = "Clôture forcée", GroupName = GSession, Order = 40)]
        public TimeSpan Flatten { get => _cfg.Flatten; set { _cfg.Flatten = value; RecalculateValues(); } }

        [Display(Name = "Pullback VWAP/EMA + delta", GroupName = GSetups, Order = 10)]
        public bool UsePullback { get => _cfg.UseVwapPullback; set { _cfg.UseVwapPullback = value; RecalculateValues(); } }

        [Display(Name = "Cassure opening range (expérimental)", GroupName = GSetups, Order = 20)]
        public bool UseOrb { get => _cfg.UseOpeningRange; set { _cfg.UseOpeningRange = value; RecalculateValues(); } }

        [Display(Name = "Balayage veille/overnight + rejet", GroupName = GSetups, Order = 25)]
        public bool UseSweep { get => _cfg.UseLevelSweep; set { _cfg.UseLevelSweep = value; RecalculateValues(); } }

        [Display(Name = "Autoriser achats", GroupName = GSetups, Order = 30)]
        public bool AllowLong { get => _cfg.AllowLong; set { _cfg.AllowLong = value; RecalculateValues(); } }

        [Display(Name = "Autoriser ventes", GroupName = GSetups, Order = 40)]
        public bool AllowShort { get => _cfg.AllowShort; set { _cfg.AllowShort = value; RecalculateValues(); } }

        [Display(Name = "EMA rapide", GroupName = GSetups, Order = 50)]
        [Range(2, 200)]
        public int EmaFast { get => _cfg.EmaFast; set { _cfg.EmaFast = value; RecalculateValues(); } }

        [Display(Name = "EMA lente", GroupName = GSetups, Order = 60)]
        [Range(3, 400)]
        public int EmaSlow { get => _cfg.EmaSlow; set { _cfg.EmaSlow = value; RecalculateValues(); } }

        [Display(Name = "Tolérance de contact (ticks)", GroupName = GSetups, Order = 70)]
        [Range(0, 100)]
        public int TouchTicks { get => _cfg.TouchToleranceTicks; set { _cfg.TouchToleranceTicks = value; RecalculateValues(); } }

        [Display(Name = "Delta mini (% du volume)", GroupName = GSetups, Order = 80)]
        [Range(0, 100)]
        public decimal MinDeltaPctV2 { get => _cfg.MinDeltaRatio * 100m; set { _cfg.MinDeltaRatio = value / 100m; RecalculateValues(); } }

        [Display(Name = "Volume relatif mini (x moyenne 20)", GroupName = GSetups, Order = 90)]
        [Range(0, 20)]
        public decimal MinRelVol { get => _cfg.MinRelativeVolume; set { _cfg.MinRelativeVolume = value; RecalculateValues(); } }

        [Display(Name = "Distance max à la VWAP (x ATR)", GroupName = GSetups, Order = 100)]
        [Range(0.1, 20)]
        public decimal MaxVwapAtr { get => _cfg.MaxVwapDistanceAtr; set { _cfg.MaxVwapDistanceAtr = value; RecalculateValues(); } }

        [Display(Name = "Marge du stop (ticks)", GroupName = GRisk, Order = 10)]
        [Range(0, 100)]
        public int StopBuffer { get => _cfg.StopBufferTicks; set { _cfg.StopBufferTicks = value; RecalculateValues(); } }

        [Display(Name = "Stop mini (ticks)", GroupName = GRisk, Order = 20)]
        [Range(1, 1000)]
        public int MinStop { get => _cfg.MinStopTicks; set { _cfg.MinStopTicks = value; RecalculateValues(); } }

        [Display(Name = "Stop mini (x ATR)", GroupName = GRisk, Order = 25)]
        [Range(0, 10)]
        public decimal StopMinAtr { get => _cfg.StopMinAtr; set { _cfg.StopMinAtr = value; RecalculateValues(); } }

        [Display(Name = "Stop maxi (x ATR, sinon trade ignoré)", GroupName = GRisk, Order = 27)]
        [Range(0.1, 20)]
        public decimal StopMaxAtr { get => _cfg.StopMaxAtr; set { _cfg.StopMaxAtr = value; RecalculateValues(); } }

        [Display(Name = "Stop maxi absolu (ticks)", GroupName = GRisk, Order = 30)]
        [Range(1, 2000)]
        public int MaxStopAbs { get => _cfg.MaxStopTicks; set { _cfg.MaxStopTicks = value; RecalculateValues(); } }

        [Display(Name = "Objectif (multiple de R)", GroupName = GRisk, Order = 40)]
        [Range(0.5, 20)]
        public decimal TargetR { get => _cfg.TargetR; set { _cfg.TargetR = value; RecalculateValues(); } }

        [Display(Name = "Stop au point mort à +1R", GroupName = GRisk, Order = 50)]
        public bool Breakeven { get => _cfg.MoveToBreakevenAt1R; set { _cfg.MoveToBreakevenAt1R = value; RecalculateValues(); } }

        [Display(Name = "Sortie si clôture sous/sur EMA lente", GroupName = GRisk, Order = 60)]
        public bool TrendExit { get => _cfg.TrendExitOnEmaSlow; set { _cfg.TrendExitOnEmaSlow = value; RecalculateValues(); } }

        [Display(Name = "Trades max / jour", GroupName = GRisk, Order = 70)]
        [Range(1, 50)]
        public int MaxTradesV2 { get => _cfg.MaxTradesPerDay; set { _cfg.MaxTradesPerDay = value; RecalculateValues(); } }

        [Display(Name = "Pertes max / jour (puis arrêt)", GroupName = GRisk, Order = 80)]
        [Range(1, 50)]
        public int MaxLossesV2 { get => _cfg.MaxLossesPerDay; set { _cfg.MaxLossesPerDay = value; RecalculateValues(); } }

        [Display(Name = "Valeur du tick ($) — NQ 5 / MNQ 0,5", GroupName = GCosts, Order = 10)]
        public decimal TickValue { get => _cfg.TickValue; set { _cfg.TickValue = value; RecalculateValues(); } }

        [Display(Name = "Contrats", GroupName = GCosts, Order = 20)]
        [Range(1, 100)]
        public int Contracts { get => _cfg.Contracts; set { _cfg.Contracts = value; RecalculateValues(); } }

        [Display(Name = "Commission aller-retour / contrat ($)", GroupName = GCosts, Order = 30)]
        public decimal Commission { get => _cfg.CommissionPerContractRoundTrip; set { _cfg.CommissionPerContractRoundTrip = value; RecalculateValues(); } }

        [Display(Name = "Slippage par côté (ticks)", GroupName = GCosts, Order = 40)]
        [Range(0, 20)]
        public int Slippage { get => _cfg.SlippageTicksPerSide; set { _cfg.SlippageTicksPerSide = value; RecalculateValues(); } }

        [Display(Name = "Afficher le tableau de stats", GroupName = GView, Order = 10)]
        public bool ShowStats { get; set; } = true;

        [Display(Name = "Afficher les trades (zones + ENTRÉE / SL / TP)", GroupName = GView, Order = 15)]
        public bool ShowTradeBoxes { get; set; } = true;

        [Display(Name = "Exporter les trades en CSV", GroupName = GView, Order = 20)]
        public bool ExportCsv { get; set; } = true;

        [Display(Name = "Exporter les barres (CSV, pour backtest hors ATAS)", GroupName = GView, Order = 25)]
        public bool ExportBars { get; set; } = true;

        [Display(Name = "Alerte sur nouveau signal", GroupName = GView, Order = 30)]
        public bool UseAlerts { get; set; } = true;

        [Display(Name = "Son d'alerte", GroupName = GView, Order = 40)]
        public string AlertFile { get; set; } = "alert1";

        #endregion

        protected override void OnRecalculate()
        {
            _engine = null;
            _lastClosed = -1;
            _lastAlertBar = -1;
            _barsExported = false;
            LvnReset();
        }

        protected override void OnCalculate(int bar, decimal value)
        {
            if (bar == 0 || _engine == null)
            {
                _cfg.TickSize = InstrumentInfo?.TickSize > 0 ? InstrumentInfo.TickSize : 0.25m;
                _engine = new NqEngine(_cfg);
                _lastClosed = -1;
            }
            var eng = _engine; // référence locale : un recalcul peut remettre le champ à null pendant la boucle

            // On ne traite que les barres CLÔTURÉES (la dernière barre est en formation).
            int lastClosed = bar - 1;
            for (int b = _lastClosed + 1; b <= lastClosed; b++)
            {
                var c = GetCandle(b);
                eng.ProcessClosedBar(new Bar
                {
                    TimeUtc = c.Time, Open = c.Open, High = c.High, Low = c.Low,
                    Close = c.Close, Volume = c.Volume, Delta = c.Delta
                });
                Paint(eng, b);
                LvnOnBar(eng, b, c);
                OnClosedBar(eng, b, c);
                _lastClosed = b;

                bool isRealtime = b >= CurrentBar - 2;
                if (UseAlerts && isRealtime && _lastAlertBar != b)
                {
                    string inst = InstrumentInfo?.Instrument ?? "NQ";
                    var sig = eng.PendingSignal;
                    if (sig != null && sig.Bar == b)
                    {
                        _lastAlertBar = b;
                        bool lg = sig.Side == Side.Long;
                        string setup = sig.Setup == SetupKind.LevelSweep ? "balayage de niveau" : sig.Setup == SetupKind.VwapPullback ? "pullback VWAP" : "cassure du range";
                        string txt = $"ATTENTION : prendre un {(lg ? "LONG" : "SHORT")} ici ({setup}). Entrée à l'ouverture de la bougie suivante (~{sig.EntryRef}), SL {sig.Stop}, TP {sig.Target}";
                        AddAlert(AlertFile, inst, txt, lg ? Color.FromArgb(255, 20, 120, 50) : Color.FromArgb(255, 150, 30, 30), Color.White);
                    }
                    for (int k = eng.Trades.Count - 1; k >= 0 && k >= eng.Trades.Count - 3; k--)
                    {
                        var t = eng.Trades[k];
                        if (t.ExitBar != b) continue;
                        _lastAlertBar = b;
                        string why = t.Reason switch { ExitReason.Target => "TP atteint", ExitReason.Stop => "SL touché", ExitReason.TrendExit => "clôture de l'autre côté de l'EMA 21 : SORTEZ au marché", ExitReason.SessionEnd => "fin de séance : SORTEZ au marché", _ => "sortie" };
                        string txt = $"FIN DU {(t.Side == Side.Long ? "LONG" : "SHORT")} : {why} ({t.Exit}, {t.PnlDollars:+#,##0;-#,##0} $)";
                        AddAlert(AlertFile, inst, txt, Color.FromArgb(255, 40, 40, 50), Color.White);
                    }
                }
            }

            if (bar == CurrentBar - 1 && ExportCsv && _lvnExportBar != _lastClosed) { _lvnExportBar = _lastClosed; LvnExport(); }
            if (bar == CurrentBar - 1 && ExportCsv && eng.Trades.Count > 0)
                TryExport(eng);
            if (bar == CurrentBar - 1 && ExportBars && !_barsExported && eng.Count > 0)
            {
                _barsExported = true;
                TryExportBars(eng);
            }
        }

        private void Paint(NqEngine eng, int b)
        {
            _vwap[b] = eng.Vwap[b];
            _emaF[b] = eng.EmaFast[b];
            _emaS[b] = eng.EmaSlow[b];
            _orH[b] = eng.OrHigh[b];
            _orL[b] = eng.OrLow[b];
            _pdh[b] = eng.PrevDayHigh[b]; _pdl[b] = eng.PrevDayLow[b];
            _onh[b] = eng.OnHigh[b]; _onl[b] = eng.OnLow[b];

            var sig = eng.PendingSignal;
            if (sig != null && sig.Bar == b)
            {
                var c = GetCandle(b);
                decimal off = 2 * _cfg.TickSize;
                if (sig.Side == Side.Long) _buy[b] = c.Low - off; else _sell[b] = c.High + off;
            }

            foreach (var t in eng.Trades)
            {
                if (t.ExitBar == b)
                {
                    if (t.PnlDollars >= 0) _exitWin[b] = t.Exit; else _exitLoss[b] = t.Exit;
                }
                if (t.EntryBar <= b && (t.ExitBar < 0 || t.ExitBar >= b))
                {
                    _stop[b] = t.Stop;
                    _target[b] = t.Target;
                }
            }
        }

        private void TryExport(NqEngine eng)
        {
            try
            {
                string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                string inst = (InstrumentInfo?.Instrument ?? "NQ").Replace(' ', '_');
                foreach (char ch in Path.GetInvalidFileNameChars()) inst = inst.Replace(ch, '_');
                _csvPath = eng.ExportCsv(Path.Combine(docs, "ATAS", "NqTrading", $"backtest_{inst}.csv"));
            }
            catch { /* l'export ne doit jamais bloquer le graphique */ }
        }

        private void TryExportBars(NqEngine eng)
        {
            try
            {
                var inv = CultureInfo.InvariantCulture;
                string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                string inst = (InstrumentInfo?.Instrument ?? "NQ").Replace(' ', '_');
                foreach (char ch in Path.GetInvalidFileNameChars()) inst = inst.Replace(ch, '_');
                string dir = Path.Combine(docs, "ATAS", "NqTrading");
                Directory.CreateDirectory(dir);
                using var w = new StreamWriter(Path.Combine(dir, $"bars_{inst}.csv"));
                w.WriteLine("time_utc;open;high;low;close;volume;delta");
                for (int i = 0; i < eng.Count; i++)
                {
                    var b = eng[i];
                    w.WriteLine(string.Join(";", b.TimeUtc.ToString("yyyy-MM-dd HH:mm:ss", inv), b.Open.ToString(inv), b.High.ToString(inv),
                        b.Low.ToString(inv), b.Close.ToString(inv), b.Volume.ToString(inv), b.Delta.ToString(inv)));
                }
            }
            catch { /* l'export ne doit jamais bloquer le graphique */ }
        }

        private readonly RenderFont _lblFont = new("Arial", 10, FontStyle.Bold);
        private readonly RenderFont _bigFont = new("Arial", 12, FontStyle.Bold);

        private void DrawLabel(RenderContext ctx, string text, RenderFont font, int x, int y, Color back, Color fore)
        {
            var sz = ctx.MeasureString(text, font);
            var r = new Rectangle(x, y - sz.Height / 2 - 2, sz.Width + 10, sz.Height + 4);
            ctx.FillRectangle(back, r);
            ctx.DrawString(text, font, fore, r.X + 5, r.Y + 2);
        }

        private void DrawTrades(RenderContext ctx, NqEngine eng)
        {
            var pc = ChartInfo?.PriceChartContainer;
            if (pc == null) return;
            int first = FirstVisibleBarNumber, last = LastVisibleBarNumber;
            decimal tick = _cfg.TickSize;
            var inv = CultureInfo.GetCultureInfo("fr-FR");
            string P(decimal v) => v.ToString("0.00", CultureInfo.InvariantCulture);
            string Pts(decimal d) => (d >= 0 ? "+" : "") + d.ToString("0.##", inv) + " pts";
            var red = Color.FromArgb(255, 235, 60, 60);
            var green = Color.FromArgb(255, 40, 200, 90);
            var white = Color.FromArgb(255, 240, 240, 240);

            void Box(int x1, int x2, decimal pA, decimal pB, Color c)
            {
                int y1 = pc.GetYByPrice(Math.Max(pA, pB), false), y2 = pc.GetYByPrice(Math.Min(pA, pB), false);
                ctx.FillRectangle(c, new Rectangle(x1, y1, Math.Max(2, x2 - x1), Math.Max(1, y2 - y1)));
            }
            void Line(int x1, int x2, decimal p, Color c, int w) { int y = pc.GetYByPrice(p, false); ctx.DrawLine(new RenderPen(c, w), x1, y, x2, y); }

            // Trades réalisés et trade ouvert
            for (int k = 0; k < eng.Trades.Count; k++)
            {
                var t = eng.Trades[k];
                int endBar = t.IsOpen ? Math.Min(last, CurrentBar - 1) + 3 : t.ExitBar;
                if (endBar < first || t.EntryBar > last) continue;
                int x1 = pc.GetXByBar(t.EntryBar, true);
                int x2 = pc.GetXByBar(Math.Min(endBar, CurrentBar - 1), false) + (t.IsOpen ? 60 : 0);
                bool isLong = t.Side == Side.Long;
                Box(x1, x2, t.Entry, t.Target, Color.FromArgb(55, 40, 200, 90));   // zone de gain
                Box(x1, x2, t.Entry, t.InitialStop, Color.FromArgb(55, 235, 60, 60)); // zone de risque
                Line(x1, x2, t.Entry, white, 2);
                Line(x1, x2, t.InitialStop, red, 2);
                Line(x1, x2, t.Target, green, 2);

                int lx = x2 + 4;
                DrawLabel(ctx, $"{(isLong ? "ACHAT" : "VENTE")} {P(t.Entry)}", _lblFont, lx, pc.GetYByPrice(t.Entry, false), Color.FromArgb(230, 60, 60, 70), white);
                DrawLabel(ctx, $"SL {P(t.InitialStop)}  ({Pts(-Math.Abs(t.Entry - t.InitialStop))})", _lblFont, lx, pc.GetYByPrice(t.InitialStop, false), Color.FromArgb(230, 150, 30, 30), white);
                DrawLabel(ctx, $"TP {P(t.Target)}  ({Pts(Math.Abs(t.Target - t.Entry))})", _lblFont, lx, pc.GetYByPrice(t.Target, false), Color.FromArgb(230, 20, 120, 50), white);

                if (!t.IsOpen)
                {
                    decimal pts = (t.Exit - t.Entry) * (int)t.Side;
                    string why = t.Reason switch { ExitReason.Target => "TP", ExitReason.Stop => "SL", ExitReason.TrendExit => "sortie EMA21", ExitReason.SessionEnd => "fin de séance", _ => "point mort" };
                    int ex = pc.GetXByBar(t.ExitBar, false);
                    DrawLabel(ctx, $"{why} {Pts(pts)}  {t.PnlDollars.ToString("+#,##0;-#,##0", inv)} $", _lblFont, ex - 40,
                        pc.GetYByPrice(t.Exit, false) + (pts >= 0 ? -16 : 16), t.PnlDollars >= 0 ? Color.FromArgb(230, 20, 120, 50) : Color.FromArgb(230, 150, 30, 30), white);
                }
            }

            // Signal en attente : entrée à l'ouverture de la prochaine bougie
            var sig = eng.PendingSignal;
            if (sig != null && sig.Bar >= first - 1)
            {
                bool isLong = sig.Side == Side.Long;
                int x1 = pc.GetXByBar(Math.Min(sig.Bar, CurrentBar - 1), false);
                int x2 = x1 + 120;
                Box(x1, x2, sig.EntryRef, sig.Target, Color.FromArgb(55, 40, 200, 90));
                Box(x1, x2, sig.EntryRef, sig.Stop, Color.FromArgb(55, 235, 60, 60));
                Line(x1, x2, sig.EntryRef, white, 2); Line(x1, x2, sig.Stop, red, 2); Line(x1, x2, sig.Target, green, 2);
                DrawLabel(ctx, $"{(isLong ? "▲ ACHAT" : "▼ VENTE")} à l'ouverture de la prochaine bougie", _bigFont, x2 + 4, pc.GetYByPrice(sig.EntryRef, false),
                    isLong ? Color.FromArgb(240, 20, 120, 50) : Color.FromArgb(240, 150, 30, 30), white);
                DrawLabel(ctx, $"SL {P(sig.Stop)}", _lblFont, x2 + 4, pc.GetYByPrice(sig.Stop, false), Color.FromArgb(230, 150, 30, 30), white);
                DrawLabel(ctx, $"TP {P(sig.Target)}", _lblFont, x2 + 4, pc.GetYByPrice(sig.Target, false), Color.FromArgb(230, 20, 120, 50), white);
            }
        }

        protected override void OnRender(RenderContext context, DrawingLayouts layout)
        {
            var eng = _engine;
            if (eng == null || ChartInfo == null) return;
            if (ShowLvn)
            {
                try { DrawLvn(context); } catch { }
            }
            if (ShowTradeBoxes)
            {
                try { DrawTrades(context, eng); } catch { /* le dessin ne doit jamais bloquer le graphique */ }
            }
            if (!ShowStats) return;
            var st = eng.ComputeStats();
            var inv = CultureInfo.GetCultureInfo("fr-FR");
            string Money(decimal v) => v.ToString("#,##0", inv) + " $";

            string[] lines =
            {
                "NQ PRO v2.1 — BACKTEST (barres chargées)",
                st.Trades == 0 ? "Aucun trade : chargez plus de jours" :
                $"Période  {st.From:dd/MM/yy} → {st.To:dd/MM/yy}  ({st.Days} j)",
                $"Trades   {st.Trades}   (L {st.Longs} / S {st.Shorts})",
                $"Réussite {st.WinRate:P1}   (L {(st.Longs > 0 ? (decimal)st.LongWins / st.Longs : 0):P0} / S {(st.Shorts > 0 ? (decimal)st.ShortWins / st.Shorts : 0):P0})",
                $"P&L net  {Money(st.NetPnl)}",
                $"PF       {st.ProfitFactor:0.00}    Espérance {Money(st.Expectancy)} ({st.ExpectancyR:0.00} R)",
                $"Gain moy {Money(st.AvgWin)}  Perte moy {Money(-st.AvgLoss)}",
                $"Max DD   {Money(-st.MaxDrawdown)}   Pertes consécutives {st.MaxConsecutiveLosses}",
                $"Meilleur {Money(st.BestTrade)}  Pire {Money(st.WorstTrade)}",
                $"Sharpe/trade {st.SharpePerTrade:0.00}   Durée moy {st.AvgBarsInTrade:0.0} barres",
                eng.OpenTrade != null
                    ? $"EN POSITION {(eng.OpenTrade.Side == Side.Long ? "ACHAT" : "VENTE")} @ {eng.OpenTrade.Entry}  SL {eng.OpenTrade.Stop}  TP {eng.OpenTrade.Target}"
                    : "Hors position",
                "Analyse seulement : aucun ordre envoyé",
            };

            int w = 0, h = 0;
            foreach (var l in lines) { var sz = context.MeasureString(l, _font); w = Math.Max(w, sz.Width); h += sz.Height + 2; }
            var region = Container?.Region ?? new Rectangle(0, 0, 800, 600);
            var rect = new Rectangle(region.X + 10, region.Y + 30, w + 20, h + 12);
            context.FillRectangle(Color.FromArgb(215, 15, 18, 28), rect);
            context.DrawRectangle(new RenderPen(Color.FromArgb(255, 60, 70, 90)), rect);

            int y = rect.Y + 6;
            for (int i = 0; i < lines.Length; i++)
            {
                var col = i == 0 ? Color.Gold
                    : i == 4 ? (st.NetPnl >= 0 ? Color.LimeGreen : Color.OrangeRed)
                    : i == lines.Length - 1 ? Color.Gray : Color.Gainsboro;
                context.DrawString(lines[i], i == 0 ? _fontBold : _font, col, rect.X + 10, y);
                y += context.MeasureString(lines[i], _font).Height + 2;
            }
        }
    }
}
