// Vérifications du moteur sur données synthétiques (pas une mesure de performance réelle).
using NqTrading.Engine;

int failures = 0;
void Check(bool ok, string what) { Console.WriteLine((ok ? "OK   " : "FAIL ") + what); if (!ok) failures++; }

var tz = NqEngine.ResolveTz("America/New_York");
DateTime NyToUtc(DateTime ny) => TimeZoneInfo.ConvertTimeToUtc(ny, tz);

// 1) Marche aléatoire sur 40 jours de barres M5 (séance complète 18h-17h)
var rnd = new Random(42);
var eng = new NqEngine(new EngineSettings());
decimal px = 20000m;
var day = new DateTime(2026, 9, 1);
int bars = 0;
for (int d = 0; d < 60; d++)
{
    var date = day.AddDays(d);
    if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
    for (var t = date.AddHours(0); t < date.AddHours(17); t = t.AddMinutes(5))
    {
        decimal drift = (decimal)(rnd.NextDouble() - 0.49) * 12m;
        decimal o = px, c = Math.Round((px + drift) * 4) / 4;
        decimal h = Math.Max(o, c) + Math.Round((decimal)rnd.NextDouble() * 16) / 4;
        decimal l = Math.Min(o, c) - Math.Round((decimal)rnd.NextDouble() * 16) / 4;
        decimal v = 500 + rnd.Next(2500);
        decimal delta = Math.Round(v * (c - o) / Math.Max(1m, h - l) * 0.6m);
        eng.ProcessClosedBar(new Bar { TimeUtc = NyToUtc(t), Open = o, High = h, Low = l, Close = c, Volume = v, Delta = delta });
        px = c; bars++;
    }
}
var st = eng.ComputeStats();
Console.WriteLine($"Barres {bars}, signaux {eng.Signals.Count}, trades {st.Trades}, WR {st.WinRate:P1}, PF {st.ProfitFactor:0.00}, net {st.NetPnl:0}$, DD {st.MaxDrawdown:0}$");
Check(st.Trades > 0, "des trades sont générés");
Check(eng.Trades.All(t => t.IsOpen || t.ExitBar >= t.EntryBar), "sortie jamais avant l'entrée");
Check(eng.Trades.All(t => t.EntryBar > t.SignalBar), "entrée toujours après la barre du signal (pas de look-ahead)");
Check(eng.Trades.Where(t => !t.IsOpen).All(t => t.ExitTimeNy.TimeOfDay <= new TimeSpan(16, 0, 0) && t.EntryTimeNy.TimeOfDay >= new TimeSpan(9, 30, 0)), "trades uniquement en RTH");
var perDay = eng.Trades.GroupBy(t => t.EntryTimeNy.Date).Max(g => g.Count());
Check(perDay <= eng.Settings.MaxTradesPerDay, $"max trades/jour respecté ({perDay})");
Check(eng.Trades.Where(t => !t.IsOpen && t.Reason == ExitReason.Stop).All(t => t.PnlDollars < 0), "un stop initial est toujours une perte");
Check(eng.Trades.Where(t => !t.IsOpen && t.Reason == ExitReason.Target).All(t => t.R > 1.5m), "un objectif touché vaut ~2R");
decimal sum = eng.Trades.Where(t => !t.IsOpen).Sum(t => t.PnlDollars);
Check(Math.Abs(sum - st.NetPnl) < 0.01m, "P&L net = somme des trades");
var csv = eng.ExportCsv(Path.Combine(Path.GetTempPath(), "nq_check.csv"));
Check(File.ReadAllLines(csv).Length == st.Trades + 1, "export CSV complet");

// 2) Scénario déterministe : stop et objectif dans la même barre → stop compté
var s2 = new EngineSettings { UseVwapPullback = false, UseOpeningRange = true, MinRelativeVolume = 0, TrendExitOnEmaSlow = false };
var e2 = new NqEngine(s2);
var d0 = new DateTime(2026, 10, 6, 0, 0, 0);
decimal p = 20000;
for (var t = d0.AddHours(8); t < d0.AddHours(9.5); t = t.AddMinutes(5)) e2.ProcessClosedBar(new Bar { TimeUtc = NyToUtc(t), Open = p, High = p + 1, Low = p - 1, Close = p, Volume = 1000, Delta = 0 });
for (var t = d0.AddHours(9.5); t < d0.AddHours(9.75); t = t.AddMinutes(5)) e2.ProcessClosedBar(new Bar { TimeUtc = NyToUtc(t), Open = p, High = p + 5, Low = p - 5, Close = p, Volume = 1000, Delta = 0 });
// cassure haussière avec delta acheteur
e2.ProcessClosedBar(new Bar { TimeUtc = NyToUtc(d0.AddHours(9.75)), Open = p + 4, High = p + 9, Low = p + 3, Close = p + 8, Volume = 2000, Delta = 600 });
Check(e2.PendingSignal != null && e2.PendingSignal.Side == Side.Long, "signal ORB achat détecté");
// barre suivante : touche stop ET objectif
e2.ProcessClosedBar(new Bar { TimeUtc = NyToUtc(d0.AddHours(9.75).AddMinutes(5)), Open = p + 8, High = p + 40, Low = p - 20, Close = p, Volume = 2000, Delta = 0 });
var tr = e2.Trades.Single();
Check(tr.Reason == ExitReason.Stop, "stop prioritaire si stop et objectif dans la même barre (hypothèse prudente)");
Check(tr.PnlDollars < 0, $"perte comptée ({tr.PnlDollars:0.00} $, frais et slippage inclus)");

Console.WriteLine(failures == 0 ? "TOUT EST OK" : $"{failures} ÉCHEC(S)");
return failures == 0 ? 0 : 1;
