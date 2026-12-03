// Backtest hors ATAS sur un export bars_*.csv de l'indicateur.
// Usage : dotnet run -- bars_NQ.csv [dateCoupureOOS yyyy-MM-dd]
// Grille de réglages évaluée sur la période d'apprentissage, puis le meilleur jeu est vérifié sur la période hors échantillon.
using System.Globalization;
using NqTrading.Engine;

var inv = CultureInfo.InvariantCulture;
var bars = File.ReadLines(args[0]).Skip(1).Where(l => l.Length > 0).Select(l =>
{
    var f = l.Split(';');
    return new Bar { TimeUtc = DateTime.ParseExact(f[0], "yyyy-MM-dd HH:mm:ss", inv), Open = decimal.Parse(f[1], inv), High = decimal.Parse(f[2], inv),
        Low = decimal.Parse(f[3], inv), Close = decimal.Parse(f[4], inv), Volume = decimal.Parse(f[5], inv), Delta = decimal.Parse(f[6], inv) };
}).ToList();
Console.WriteLine($"{bars.Count} barres, {bars[0].TimeUtc:yyyy-MM-dd} → {bars[^1].TimeUtc:yyyy-MM-dd}");
string mode = args.Length > 2 ? args[2].ToLowerInvariant() : "us";
EngineSettings NewSettings()
{
    var s = new EngineSettings();
    if (mode == "london")
    {   // Séance de Londres : 08:00 → 14:30 heure de Londres = 03:00 → 09:30 ET (09:00 → 15:30 Bruxelles)
        s.RthStart = new TimeSpan(3, 0, 0); s.OpeningRangeEnd = new TimeSpan(3, 15, 0);
        s.LastEntry = new TimeSpan(6, 0, 0); s.Flatten = new TimeSpan(9, 25, 0); s.SessionEnd = new TimeSpan(9, 30, 0);
    }
    return s;
}
Console.WriteLine($"Séance : {mode}");
DateTime cut = args.Length > 1 ? DateTime.Parse(args[1], inv) : bars[0].TimeUtc.AddTicks((bars[^1].TimeUtc - bars[0].TimeUtc).Ticks * 3 / 4);
Console.WriteLine($"Apprentissage < {cut:yyyy-MM-dd} <= hors échantillon");

(BacktestStats all, BacktestStats ins, BacktestStats oos, NqEngine eng) Run(EngineSettings s)
{
    var e = new NqEngine(s);
    foreach (var b in bars) e.ProcessClosedBar(b);
    var closed = e.Trades.Where(t => !t.IsOpen).ToList();
    BacktestStats Sub(Func<Trade, bool> f)
    {
        var e2 = new NqEngine(s); e2.Trades.AddRange(closed.Where(f)); return e2.ComputeStats();
    }
    var cutNy = e.ToNy(cut);
    return (e.ComputeStats(), Sub(t => t.EntryTimeNy < cutNy), Sub(t => t.EntryTimeNy >= cutNy), e);
}
string Fmt(BacktestStats s) => s.Trades == 0 ? "0 trade" :
    $"{s.Trades,4} tr | WR {s.WinRate,6:P1} | PF {s.ProfitFactor,5:0.00} | net {s.NetPnl,8:0}$ | {s.ExpectancyR,5:0.00}R/tr | DD {s.MaxDrawdown,6:0}$";

var baseline = Run(NewSettings());
Console.WriteLine("DÉFAUT      tout: " + Fmt(baseline.all));
Console.WriteLine("            IS  : " + Fmt(baseline.ins));
Console.WriteLine("            OOS : " + Fmt(baseline.oos));

var results = new List<(string name, EngineSettings s, BacktestStats ins, BacktestStats oos, BacktestStats all)>();
foreach (var pb in new[] { true, false })
foreach (var sw in new[] { true, false })
foreach (var delta in new[] { 0.0m, 0.05m, 0.10m })
foreach (var tr in new[] { 1.5m, 2.0m, 3.0m })
foreach (var smin in new[] { 0.5m, 1.0m })
foreach (var trend in new[] { true, false })
foreach (var be in new[] { true, false })
foreach (var lastEntry in mode == "london" ? new[] { new TimeSpan(9, 0, 0), new TimeSpan(6, 0, 0) } : new[] { new TimeSpan(15, 30, 0), new TimeSpan(12, 0, 0) })
{
    if (!pb && !sw) continue;
    var s = NewSettings();
    s.UseVwapPullback = pb; s.UseLevelSweep = sw; s.MinDeltaRatio = delta; s.TargetR = tr; s.StopMinAtr = smin;
    s.TrendExitOnEmaSlow = trend; s.MoveToBreakevenAt1R = be; s.LastEntry = lastEntry;
    var r = Run(s);
    results.Add(($"pb={pb,-5} sweep={sw,-5} delta={delta:0.00} tgt={tr}R stopMin={smin}ATR trendExit={trend,-5} BE={be,-5} dernièreEntrée={lastEntry:hh\\:mm}", s, r.ins, r.oos, r.all));
}
Console.WriteLine($"\n{results.Count} combinaisons testées ; {results.Count(r => r.ins.Trades >= 20 && r.ins.ExpectancyR > 0)} positives sur l'apprentissage, dont {results.Count(r => r.ins.Trades >= 20 && r.ins.ExpectancyR > 0 && r.oos.ExpectancyR > 0)} encore positives hors échantillon.");
Console.WriteLine("\nTOP 10 sur l'apprentissage (min 20 trades), avec leur résultat hors échantillon :");
foreach (var r in results.Where(r => r.ins.Trades >= 20).OrderByDescending(r => r.ins.ExpectancyR).Take(10))
    Console.WriteLine($"{r.name}\n   IS  {Fmt(r.ins)}\n   OOS {Fmt(r.oos)}");

// Répartition par setup / sens / mois pour le défaut
Console.WriteLine("\nDÉFAUT v2 par setup et sens :");
foreach (var g in baseline.eng.Trades.Where(t => !t.IsOpen).GroupBy(t => $"{t.Setup} {t.Side}"))
    Console.WriteLine($"  {g.Key,-28} {g.Count(),4} tr  net {g.Sum(t => t.PnlDollars),8:0}$  {g.Average(t => t.R),5:0.00}R/tr");
Console.WriteLine("DÉFAUT v2 par mois :");
foreach (var g in baseline.eng.Trades.Where(t => !t.IsOpen).GroupBy(t => t.EntryTimeNy.ToString("yyyy-MM")))
    Console.WriteLine($"  {g.Key} {g.Count(),4} tr  net {g.Sum(t => t.PnlDollars),8:0}$");
