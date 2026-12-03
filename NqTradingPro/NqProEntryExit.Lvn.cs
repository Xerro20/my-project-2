// Zones LVN (low volume nodes) du profil de volume de chaque séance US, prolongées jusqu'au retest.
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
        }

        private readonly List<LvnZone> _lvn = new();
        private readonly Dictionary<decimal, decimal> _sessProfile = new();
        private DateTime _sessProfileDate = DateTime.MinValue;
        private bool _sessProfileOpen;
        private readonly RenderFont _lvnFont = new("Arial", 8);

        [Display(Name = "Afficher les zones LVN", GroupName = GLvn, Order = 10)]
        public bool ShowLvn { get; set; } = true;

        [Display(Name = "Taille d'un palier du profil (ticks)", GroupName = GLvn, Order = 20)]
        [Range(1, 400)]
        public int LvnBinTicks { get => _lvnBin; set { _lvnBin = Math.Max(1, value); RecalculateValues(); } }
        private int _lvnBin = 20; // 5 points NQ

        [Display(Name = "Seuil LVN (% du volume moyen)", GroupName = GLvn, Order = 30)]
        [Range(1, 100)]
        public int LvnThresholdPct { get => _lvnPct; set { _lvnPct = value; RecalculateValues(); } }
        private int _lvnPct = 40;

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
            _sessProfileDate = DateTime.MinValue; _sessProfileOpen = false;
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
            bool inSession = tod >= _cfg.RthStart && tod < _cfg.SessionEnd;
            if (inSession)
            {
                if (_sessProfileOpen && date != _sessProfileDate) LvnFinalize(b - 1);
                if (!_sessProfileOpen) { _sessProfile.Clear(); _sessProfileDate = date; _sessProfileOpen = true; }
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
            if (_sessProfile.Count < 7) return;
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
            decimal thr = mean * _lvnPct / 100m;
            int edge = Math.Max(2, n / 10); // on ignore les extrémités du profil (queues naturelles)
            var cands = new List<(int i, decimal v)>();
            for (int i = edge; i < n - edge; i++)
                if (sm[i] <= thr && sm[i] <= sm[i - 1] && sm[i] <= sm[i + 1]
                    && sm.Skip(0).Take(i).Max() > 2 * sm[i] && sm.Skip(i + 1).Max() > 2 * sm[i]) // vraie vallée entre deux zones de volume
                    cands.Add((i, sm[i]));
            foreach (var (i, _) in cands.OrderBy(c => c.v).Take(_lvnMax))
            {
                // étend la zone aux paliers voisins encore sous le seuil
                int lo = i, hi = i;
                while (lo - 1 >= edge && sm[lo - 1] <= thr && i - (lo - 1) < 3) lo--;
                while (hi + 1 < n - edge && sm[hi + 1] <= thr && (hi + 1) - i < 3) hi++;
                _lvn.Add(new LvnZone { Low = full[lo].p, High = full[hi].p + binSize, StartBar = lastSessionBar, Session = _sessProfileDate });
            }
            // on garde une mémoire raisonnable
            if (_lvn.Count > 400) _lvn.RemoveRange(0, _lvn.Count - 400);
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
                    ? $"LVN {z.Low.ToString("0.##", inv)}–{z.High.ToString("0.##", inv)} · retestée"
                    : $"LVN {z.Low.ToString("0.##", inv)}–{z.High.ToString("0.##", inv)} · séance {z.Session:dd/MM}";
                var sz = ctx.MeasureString(txt, _lvnFont);
                int lx = z.EndBar >= 0 ? x2 - sz.Width - 8 : rightEdge - sz.Width - 70;
                var lr = new Rectangle(Math.Max(x1, lx), r.Y + r.Height / 2 - sz.Height / 2 - 1, sz.Width + 6, sz.Height + 2);
                ctx.FillRectangle(labelBack, lr);
                ctx.DrawString(txt, _lvnFont, labelFore, lr.X + 3, lr.Y + 1);
            }
        }
    }
}
