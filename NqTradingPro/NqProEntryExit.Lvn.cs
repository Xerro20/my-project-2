// Zones LVN (low volume nodes) du profil de volume de chaque séance (Asie, Londres, US), prolongées jusqu'au retest.
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using System.Globalization;
using System.Linq;
using ATAS.Indicators;
using NqTrading.Engine;
using OFT.Rendering.Context;
using OFT.Rendering.Tools;

namespace NqTrading
{
    public partial class NqProEntryExit
    {
        private const string GLvn = "6. Zones LVN";

        private sealed class LvnZone
        {
            public decimal Low, High;
            public int StartBar;
            public int EndBar = -1; // -1 = pas encore retestée
            public DateTime Session;
            public string Name = "US";
        }

        private readonly List<LvnZone> _lvn = new();
        private readonly Dictionary<decimal, decimal> _sessProfile = new();
        private DateTime _sessProfileDate = DateTime.MinValue;
        private string _sessProfileName = "";
        private bool _sessProfileOpen;
        private int _lvnExportBar = -1;
        private bool _sessLevels;
        private readonly List<string> _lvnDiag = new();
        private readonly RenderFont _lvnFont = new("Arial", 8);

        [Display(Name = "Afficher les zones LVN", GroupName = GLvn, Order = 10)]
        public bool ShowLvn { get; set; } = true;

        public enum LvnSessions { AsieLondresUs, JourneeComplete, UsSeulement }

        [Display(Name = "Profils utilisés", GroupName = GLvn, Order = 15)]
        public LvnSessions LvnMode { get => _lvnMode; set { _lvnMode = value; RecalculateValues(); } }
        private LvnSessions _lvnMode = LvnSessions.AsieLondresUs;

        [Display(Name = "Taille d'un palier du profil (ticks)", GroupName = GLvn, Order = 20)]
        [Range(1, 400)]
        public int LvnBinTicks { get => _lvnBin; set { _lvnBin = Math.Max(1, value); RecalculateValues(); } }
        private int _lvnBin = 20; // 5 points NQ

        [Display(Name = "Profondeur LVN (% du volume des sommets voisins)", GroupName = GLvn, Order = 30)]
        [Range(1, 100)]
        public int LvnDepthPct { get => _lvnPct; set { _lvnPct = value; RecalculateValues(); } }
        private int _lvnPct = 35;

        [Display(Name = "LVN max par séance", GroupName = GLvn, Order = 40)]
        [Range(1, 20)]
        public int LvnMaxPerSession { get => _lvnMax; set { _lvnMax = value; RecalculateValues(); } }
        private int _lvnMax = 4;

        [Display(Name = "Masquer les LVN déjà retestées", GroupName = GLvn, Order = 50)]
        public bool LvnHideRetested { get; set; } = false;

        [Display(Name = "Opacité des zones (0-255)", GroupName = GLvn, Order = 60)]
        [Range(5, 255)]
        public int LvnAlpha { get; set; } = 40;

        private void LvnReset()
        {
            _lvn.Clear(); _sessProfile.Clear();
            _sessProfileDate = DateTime.MinValue; _sessProfileOpen = false; _lvnExportBar = -1; _lvnDiag.Clear();
        }

        /// <summary>Appelé pour chaque barre clôturée, dans l'ordre.</summary>
        private void LvnOnBar(NqEngine eng, int b, IndicatorCandle c)
        {
            // 1) Retest des zones ouvertes : la barre touche la zone
            for (int k = 0; k < _lvn.Count; k++)
            {
                var z = _lvn[k];
                if (z.EndBar < 0 && b > z.StartBar && c.Low <= z.High && c.High >= z.Low) z.EndBar = b;
            }

            // 2) Profil de la séance US en cours (volume réel par prix, issu du footprint)
            var tod = eng.ToNy(c.Time).TimeOfDay;
            var date = eng.ToNy(c.Time).Date;
            // Séance du profil (heure de New York) : Asie 18:00→03:00, Londres 03:00→09:30, US 09:30→17:00
            string name = null; DateTime sKey = date;
            var asiaStart = new TimeSpan(18, 0, 0);
            switch (_lvnMode)
            {
                case LvnSessions.UsSeulement:
                    if (tod >= _cfg.RthStart && tod < _cfg.SessionEnd) name = "US";
                    break;
                case LvnSessions.JourneeComplete:
                    if (tod >= asiaStart) { name = "Jour"; sKey = date.AddDays(1); }
                    else if (tod < new TimeSpan(17, 0, 0)) name = "Jour";
                    break;
                default:
                    if (tod >= asiaStart) { name = "Asie"; sKey = date.AddDays(1); }
                    else if (tod < new TimeSpan(3, 0, 0)) name = "Asie";
                    else if (tod < _cfg.RthStart) name = "Londres";
                    else if (tod < new TimeSpan(17, 0, 0)) name = "US";
                    break;
            }
            bool inSession = name != null;
            if (inSession)
            {
                if (_sessProfileOpen && (sKey != _sessProfileDate || name != _sessProfileName)) LvnFinalize(b - 1);
                if (!_sessProfileOpen) { _sessProfile.Clear(); _sessProfileDate = sKey; _sessProfileName = name; _sessProfileOpen = true; _sessLevels = false; }
                decimal binSize = _lvnBin * _cfg.TickSize;
                bool any = false;
                try
                {
                    foreach (var lvl in c.GetAllPriceLevels())
                    {
                        any = true;
                        decimal key = Math.Floor(lvl.Price / binSize) * binSize;
                        _sessProfile[key] = _sessProfile.TryGetValue(key, out var v) ? v + lvl.Volume : lvl.Volume;
                    }
                }
                catch { any = false; }
                if (any) _sessLevels = true;
                if (!any && c.Volume > 0)
                {   // pas de niveaux de prix : volume réparti uniformément sur la bougie
                    var bins = new List<decimal>();
                    for (decimal p = Math.Floor(c.Low / binSize) * binSize; p <= c.High; p += binSize) bins.Add(p);
                    foreach (var key in bins) _sessProfile[key] = (_sessProfile.TryGetValue(key, out var v) ? v : 0) + c.Volume / bins.Count;
                }
            }
            else if (_sessProfileOpen)
            {
                LvnFinalize(b - 1);
            }
        }

        private void LvnFinalize(int lastSessionBar)
        {
            _sessProfileOpen = false;
            if (_sessProfile.Count < 7) { _lvnDiag.Add($"{_sessProfileDate:yyyy-MM-dd};{_sessProfileName};{lastSessionBar};{(_sessLevels ? 1 : 0)};{_sessProfile.Count};0;0"); return; }
            decimal binSize = _lvnBin * _cfg.TickSize;
            var keys = _sessProfile.Keys.OrderBy(k => k).ToList();
            // profil continu (paliers vides = 0) puis lissage sur 3 paliers
            var full = new List<(decimal p, decimal v)>();
            for (decimal p = keys[0]; p <= keys[^1]; p += binSize) full.Add((p, _sessProfile.TryGetValue(p, out var v) ? v : 0));
            int n = full.Count;
            if (n < 7) return;
            var sm = new decimal[n];
            for (int i = 0; i < n; i++)
            {
                decimal s = 0; int cnt = 0;
                for (int j = Math.Max(0, i - 1); j <= Math.Min(n - 1, i + 1); j++) { s += full[j].v; cnt++; }
                sm[i] = s / cnt;
            }
            decimal mean = sm.Average();
            int edge = Math.Max(2, n / 10); // on ignore les extrémités du profil (queues naturelles)
            // Vallée = minimum local nettement plus bas que le plus haut volume de CHAQUE côté
            // (profondeur relative : fonctionne aussi sur les journées de tendance au profil allongé).
            var leftMax = new decimal[n]; var rightMax = new decimal[n];
            for (int i = 0; i < n; i++) leftMax[i] = Math.Max(i > 0 ? leftMax[i - 1] : 0, sm[i]);
            for (int i = n - 1; i >= 0; i--) rightMax[i] = Math.Max(i < n - 1 ? rightMax[i + 1] : 0, sm[i]);
            var cands = new List<(int i, decimal v)>();
            for (int i = edge; i < n - edge; i++)
            {
                decimal side = Math.Min(leftMax[i - 1], rightMax[i + 1]);
                if (side <= 0 || sm[i] > sm[i - 1] || sm[i] > sm[i + 1] || sm[i] >= mean) continue;
                decimal ratio = sm[i] / side;
                if (ratio * 100m <= _lvnPct) cands.Add((i, ratio));
            }
            _lvnDiag.Add($"{_sessProfileDate:yyyy-MM-dd};{_sessProfileName};{lastSessionBar};{(_sessLevels ? 1 : 0)};{n};{mean.ToString("0", CultureInfo.InvariantCulture)};{cands.Count}");
            if (_lvnDiag.Count > 300) _lvnDiag.RemoveAt(0);
            foreach (var (i, _) in cands.OrderBy(c => c.v).Take(_lvnMax))
            {
                // étend la zone aux paliers voisins encore sous le seuil
                int lo = i, hi = i;
                decimal zt = Math.Max(sm[i] * 1.5m, Math.Min(leftMax[i - 1], rightMax[i + 1]) * _lvnPct / 200m);
                while (lo - 1 >= edge && sm[lo - 1] <= zt && i - (lo - 1) < 3) lo--;
                while (hi + 1 < n - edge && sm[hi + 1] <= zt && (hi + 1) - i < 3) hi++;
                _lvn.Add(new LvnZone { Low = full[lo].p, High = full[hi].p + binSize, StartBar = lastSessionBar, Session = _sessProfileDate, Name = _sessProfileName });
            }
            // on garde une mémoire raisonnable
            if (_lvn.Count > 800) _lvn.RemoveRange(0, _lvn.Count - 800);
        }

        private void DrawLvn(RenderContext ctx)
        {
            var pc = ChartInfo?.PriceChartContainer;
            if (pc == null || _lvn.Count == 0) return;
            int first = FirstVisibleBarNumber, last = LastVisibleBarNumber;
            int rightEdge = (Container?.Region.Right ?? pc.GetXByBar(last, false) + 50);
            var fill = Color.FromArgb(Math.Clamp(LvnAlpha, 5, 255), 170, 110, 255);
            var border = Color.FromArgb(Math.Clamp(LvnAlpha * 2, 10, 255), 170, 110, 255);
            var labelBack = Color.FromArgb(70, 30, 20, 50);
            var labelFore = Color.FromArgb(220, 220, 200, 255);
            var inv = CultureInfo.InvariantCulture;
            for (int k = 0; k < _lvn.Count; k++)
            {
                var z = _lvn[k];
                if (z.EndBar >= 0 && LvnHideRetested) continue;
                if (z.StartBar > last || (z.EndBar >= 0 && z.EndBar < first)) continue;
                int x1 = pc.GetXByBar(Math.Max(z.StartBar, first), true);
                int x2 = z.EndBar >= 0 ? pc.GetXByBar(z.EndBar, false) : rightEdge;
                int y1 = pc.GetYByPrice(z.High, false), y2 = pc.GetYByPrice(z.Low, false);
                var r = new Rectangle(x1, Math.Min(y1, y2), Math.Max(2, x2 - x1), Math.Max(2, Math.Abs(y2 - y1)));
                ctx.FillRectangle(fill, r);
                ctx.DrawRectangle(new RenderPen(border), r);
                string txt = z.EndBar >= 0
                    ? $"LVN {z.Name} {z.Low.ToString("0.##", inv)}–{z.High.ToString("0.##", inv)} · retestée"
                    : $"LVN {z.Name} {z.Session:dd/MM} · {z.Low.ToString("0.##", inv)}–{z.High.ToString("0.##", inv)}";
                var sz = ctx.MeasureString(txt, _lvnFont);
                int lx = z.EndBar >= 0 ? x2 - sz.Width - 8 : rightEdge - sz.Width - 70;
                var lr = new Rectangle(Math.Max(x1, lx), r.Y + r.Height / 2 - sz.Height / 2 - 1, sz.Width + 6, sz.Height + 2);
                ctx.FillRectangle(labelBack, lr);
                ctx.DrawString(txt, _lvnFont, labelFore, lr.X + 3, lr.Y + 1);
            }

            // LVN non retestées hors de l'écran : repère en haut / en bas avec la distance au prix
            decimal vHigh = pc.High, vLow = pc.Low;
            if (vHigh <= vLow || CurrentBar < 1) return;
            decimal px = GetCandle(CurrentBar - 1).Close;
            var open = _lvn.Where(z => z.EndBar < 0).ToList();
            var above = open.Where(z => z.Low > vHigh).OrderBy(z => z.Low).Take(3).ToList();
            var below = open.Where(z => z.High < vLow).OrderByDescending(z => z.High).Take(3).ToList();
            var region = Container?.Region ?? new Rectangle(0, 0, rightEdge, 600);
            int yTop = region.Y + 6, yBot = region.Bottom - 20;
            foreach (var (list, up) in new[] { (above, true), (below, false) })
            {
                int y = up ? yTop : yBot;
                foreach (var z in list)
                {
                    decimal d = (up ? z.Low : z.High) - px;
                    string txt = $"{(up ? "▲" : "▼")} LVN {z.Name} {z.Low.ToString("0.##", inv)}–{z.High.ToString("0.##", inv)}  ({(d >= 0 ? "+" : "")}{d.ToString("0.##", inv)} pts)";
                    var sz = ctx.MeasureString(txt, _lvnFont);
                    var lr = new Rectangle(rightEdge - sz.Width - 80, y, sz.Width + 6, sz.Height + 2);
                    ctx.FillRectangle(Color.FromArgb(110, 60, 30, 110), lr);
                    ctx.DrawString(txt, _lvnFont, labelFore, lr.X + 3, lr.Y + 1);
                    y += up ? sz.Height + 4 : -(sz.Height + 4);
                }
            }
        }

        private void LvnExport()
        {
            try
            {
                var inv = CultureInfo.InvariantCulture;
                string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                string inst = (InstrumentInfo?.Instrument ?? "NQ").Replace(' ', '_');
                foreach (char ch in System.IO.Path.GetInvalidFileNameChars()) inst = inst.Replace(ch, '_');
                var sb = new System.Text.StringBuilder("session;name;low;high;start_bar;retest_bar\n");
                foreach (var z in _lvn)
                    sb.Append($"{z.Session:yyyy-MM-dd};{z.Name};{z.Low.ToString(inv)};{z.High.ToString(inv)};{z.StartBar};{z.EndBar}\n");
                string dir = System.IO.Path.Combine(docs, "ATAS", "NqTrading");
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, $"lvn_{inst}.csv"), sb.ToString());
                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, $"lvn_sessions_{inst}.csv"),
                    "session;name;last_bar;footprint;bins;mean_volume;candidates\n" + string.Join("\n", _lvnDiag) + "\n");
            }
            catch { }
        }
    }
}
