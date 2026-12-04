// NQ Pro BOT — exécute automatiquement les signaux de « NQ Pro Entrée/Sortie ».
// Sécurités : inactif par défaut, trade le compte du graphique, refuse tout compte réel sauf option « Autoriser un compte RÉEL » cochée,
// une seule position à la fois, stop et objectif posés chez le courtier (OCO), limite de perte journalière,
// clôture forcée en fin de séance.
using System;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using ATAS.DataFeedsCore;
using ATAS.Indicators;
using NqTrading.Engine;
using OFT.Rendering.Context;
using OFT.Rendering.Control;
using OFT.Rendering.Tools;

namespace NqTrading
{
    [DisplayName("NQ Pro BOT")]
    [Category("NQ Trading")]
    public class NqProBot : NqProEntryExit
    {
        private const string GBot = "0. BOT";
        private const string Tag = "NQPRO_BOT";

        [Display(Name = "Bot actif (envoie des ordres)", GroupName = GBot, Order = 1)]
        public bool BotActive { get; set; } = false;

        [Display(Name = "Autoriser un compte RÉEL (argent réel)", GroupName = GBot, Order = 3)]
        public bool AllowRealAccount { get; set; } = false;

        [Display(Name = "Contrats par trade", GroupName = GBot, Order = 3)]
        [Range(1, 10)]
        public int BotQuantity { get; set; } = 1;

        [Display(Name = "Perte max par jour ($, puis arrêt jusqu'au lendemain)", GroupName = GBot, Order = 4)]
        [Range(50, 100000)]
        public decimal BotMaxDailyLoss { get; set; } = 1000m;

        [Display(Name = "Gain max par jour ($, 0 = sans limite, puis arrêt jusqu'au lendemain)", GroupName = GBot, Order = 4)]
        [Range(0, 100000)]
        public decimal BotMaxDailyProfit { get; set; } = 0m;

        [Display(Name = "Afficher l'état du bot", GroupName = GBot, Order = 5)]
        public bool BotShowStatus { get; set; } = true;

        // ---- état ----
        private readonly object _lock = new();
        private Side _planSide;
        private decimal _planRiskTicks;
        private int _planBar = -1;
        private bool _planActive;          // entrée envoyée, en attente / position ouverte
        private bool _bracketsPlaced;
        private Order _stopOrder, _targetOrder;
        private decimal _entryAvg, _lastFillPrice;
        private OrderDirections _lastFillDir;
        private string _lastFillComment = "";
        private long _fillSeq, _entrySeq;
        private bool _exitPending;
        private int _entryQty;
        private DateTime _day = DateTime.MinValue;
        private decimal _dayPnl;
        private int _dayTrades;
        private string _halt = "";
        private string _status = "Bot inactif";
        private Rectangle _playRect = Rectangle.Empty, _stopRect = Rectangle.Empty;

        public NqProBot()
        {
            ShowLvn = false; // le bot se pose à côté de l'indicateur : pas de doublon des zones
        }

        // ------------------------------------------------------------------ sécurité compte
        private bool AccountOk(out string why)
        {
            var tm = TradingManager;
            var pf = tm?.Portfolio;
            if (tm == null || pf == null || tm.Security == null) { why = "aucun compte / instrument sélectionné sur le graphique"; return false; }
            string acc = pf.AccountID ?? "";
            if ((pf.IsRealAccount || pf.AccountKind == AccountKind.Live) && !AllowRealAccount) { why = $"compte {acc} = compte RÉEL : cochez « Autoriser un compte RÉEL » pour l'accepter"; return false; }
            why = ""; return true;
        }

        private string Where()
        {
            var tm = TradingManager;
            bool real = tm?.Portfolio != null && (tm.Portfolio.IsRealAccount || tm.Portfolio.AccountKind == AccountKind.Live);
            string sec = tm?.Security?.Code ?? InstrumentInfo?.Instrument ?? "";
            return $"{tm?.Portfolio?.AccountID}{(real ? " (RÉEL)" : "")} · {BotQuantity} × {sec}";
        }

        private decimal TickCost()
        {
            var s = TradingManager?.Security;
            if (s != null && s.TickCost > 0) return s.TickCost;
            string inst = s?.Code ?? InstrumentInfo?.Instrument ?? "";
            return inst.StartsWith("MNQ", StringComparison.OrdinalIgnoreCase) ? 0.5m : 5m;
        }

        private decimal Tick => _cfg.TickSize > 0 ? _cfg.TickSize : 0.25m;
        private decimal Round(decimal p) => Math.Round(p / Tick, MidpointRounding.AwayFromZero) * Tick;

        // ------------------------------------------------------------------ barre clôturée
        private protected override void OnClosedBar(NqEngine eng, int b, IndicatorCandle c)
        {
            try { BotOnClosedBar(eng, b, c); }
            catch (Exception ex) { Journal("ERREUR BOT", $"{ex.GetType().Name} : {ex.Message}"); }
        }

        private void BotOnClosedBar(NqEngine eng, int b, IndicatorCandle c)
        {
            // trace : signal du modèle sur une barre récente mais pas sur la barre attendue
            var ps = eng.PendingSignal;
            if (BotActive && ps != null && ps.Bar == b && b != CurrentBar - 2 && b >= CurrentBar - 4)
                Journal("signal ignoré", $"barre {b} ≠ dernière barre clôturée {CurrentBar - 2}");
            // Uniquement la barre qui vient de se clôturer, en temps réel (jamais pendant le chargement de l'historique)
            if (b != CurrentBar - 2) return;
            var pending = eng.PendingSignal;
            bool newSig = pending != null && pending.Bar == b;
            string sigTxt = newSig ? $"{(pending.Side == Side.Long ? "ACHAT" : "VENTE")} {pending.Setup} (barre {c.Time:HH:mm} UTC)" : "";
            var next = GetCandle(b + 1);
            if (next == null || (DateTime.UtcNow - next.Time).TotalMinutes > 15)
            {
                if (newSig && BotActive) Journal("signal ignoré", $"{sigTxt} : barre trop ancienne (heure bougie {next?.Time:HH:mm} vs maintenant {DateTime.UtcNow:HH:mm} UTC)");
                return;
            }

            var ny = eng.ToNy(c.Time);
            if (ny.Date != _day) { _day = ny.Date; _dayPnl = 0; _dayTrades = 0; _halt = ""; }

            if (!BotActive) { _status = "Bot inactif (réglage « Bot actif » désactivé)"; return; }
            if (newSig) Journal("signal reçu", sigTxt);
            if (!AccountOk(out var why)) { _status = "Bot bloqué : " + why; if (newSig) Journal("signal ignoré", why); return; }

            var pos = TradingManager.Position;
            decimal vol = pos?.Volume ?? 0m;
            var tod = ny.TimeOfDay;

            lock (_lock)
            {
                // 1) Sorties décidées par le modèle (clôture de l'autre côté de l'EMA lente, fin de séance)
                if (vol != 0m)
                {
                    if (!_planActive) { _status = "Position ouverte hors bot : le bot ne la gère pas et n'entre pas"; if (newSig) Journal("signal ignoré", $"position déjà ouverte sur le compte ({vol} {pos?.SecurityId})"); return; }
                    var t = eng.Trades.Count > 0 ? eng.Trades[^1] : null;
                    bool modelExit = t != null && t.ExitBar == b && (t.Reason == ExitReason.TrendExit || t.Reason == ExitReason.SessionEnd);
                    if (modelExit || tod >= _cfg.Flatten)
                    {
                        FlattenNow(modelExit ? (t.Reason == ExitReason.TrendExit ? "sortie EMA lente" : "fin de séance") : "heure de clôture forcée");
                    }
                    return;
                }

                // Entrée jamais exécutée ou position déjà soldée : on remet le bot à zéro
                if (_planActive && b > _planBar + 1)
                {
                    CancelBotOrders(); _planActive = false; _bracketsPlaced = false;
                    Journal("remise à zéro", "aucune position ouverte");
                }

                // 2) Entrées
                var sig = eng.PendingSignal;
                if (sig == null || sig.Bar != b) { _status = $"Bot actif sur {Where()} · jour {_dayPnl:+#,##0;-#,##0;0} $ · en attente d'un signal"; return; }
                if (_halt != "") { _status = "Bot arrêté pour la journée : " + _halt; Journal("signal ignoré", _halt); return; }
                if (BotMaxDailyProfit > 0 && _dayPnl >= BotMaxDailyProfit) { _halt = $"gain du jour {_dayPnl:#,##0} $ ≥ objectif {BotMaxDailyProfit:#,##0} $"; _status = "Bot arrêté pour la journée : " + _halt; Journal("signal ignoré", _halt); return; }
                if (_dayPnl <= -BotMaxDailyLoss) { _halt = $"perte du jour {_dayPnl:#,##0} $ ≥ limite {BotMaxDailyLoss:#,##0} $"; _status = "Bot arrêté pour la journée : " + _halt; Journal("signal ignoré", _halt); return; }
                if (AtasAutoBrackets(out var auto)) { _status = "Bot bloqué : " + auto; Journal("signal ignoré", auto); return; }
                if (_planActive || ActiveBotOrders().Any()) { Journal("signal ignoré", "ordre du bot encore actif"); return; }

                _planSide = sig.Side;
                _planRiskTicks = Math.Abs(sig.EntryRef - sig.Stop) / Tick;
                if (_planRiskTicks <= 0) return;
                _planActive = true; _bracketsPlaced = false; _entryQty = BotQuantity; _planBar = b;
                var order = new Order
                {
                    Portfolio = TradingManager.Portfolio,
                    Security = TradingManager.Security,
                    Direction = sig.Side == Side.Long ? OrderDirections.Buy : OrderDirections.Sell,
                    Type = OrderTypes.Market,
                    QuantityToFill = BotQuantity,
                    Comment = Tag + "_ENTREE"
                };
                _status = $"Entrée {(sig.Side == Side.Long ? "LONG" : "SHORT")} envoyée";
                Journal("entrée envoyée", $"{order.Direction} {BotQuantity} au marché, risque {_planRiskTicks} ticks, setup {sig.Setup}");
                _ = SendEntry(order);
            }
        }

        private async System.Threading.Tasks.Task SendEntry(Order order)
        {
            try { await TradingManager.OpenOrderAsync(order, false, false, false); }
            catch (Exception ex)
            {
                Journal("ORDRE REFUSÉ", $"entrée : {ex.Message}");
                lock (_lock) { _planActive = false; _status = "Entrée refusée : " + ex.Message; }
            }
        }

        // ------------------------------------------------------------------ événements de compte
        protected override void OnNewMyTrade(MyTrade myTrade)
        {
            base.OnNewMyTrade(myTrade);
            if (myTrade == null || myTrade.Price <= 0) return;
            lock (_lock)
            {
                _fillSeq++;
                _lastFillPrice = myTrade.Price;
                _lastFillDir = myTrade.OrderDirection;
                _lastFillComment = myTrade.Order?.Comment ?? "";
                if (_exitPending && myTrade.OrderDirection == ExitDir) FinishClose(myTrade.Price, _lastFillComment);
            }
        }

        private OrderDirections ExitDir => _planSide == Side.Long ? OrderDirections.Sell : OrderDirections.Buy;

        /// <summary>Le module SL/TP automatique d'ATAS (panneau de trading) poserait ses propres ordres à côté de ceux du bot.</summary>
        private bool AtasAutoBrackets(out string why)
        {
            var tm = TradingManager;
            bool sl = tm?.IsStopLossModeActivated ?? false, tp = tm?.IsTakeProfitModeActivated ?? false;
            why = sl || tp ? $"désactivez le {(sl && tp ? "SL et le TP" : sl ? "SL" : "TP")} automatique d'ATAS dans le panneau de trading de ce graphique (il couperait les trades du bot)" : "";
            return sl || tp;
        }

        private void FinishClose(decimal exit, string comment)
        {
            _exitPending = false;
            decimal pnl = exit > 0 && _entryAvg > 0 ? (exit - _entryAvg) * (int)_planSide / Tick * TickCost() * _entryQty : 0m;
            _dayPnl += pnl; _dayTrades++;
            string by = comment.StartsWith(Tag) ? comment.Replace(Tag + "_", "ordre bot ") : $"ordre HORS BOT « {comment} » (SL/TP automatique d'ATAS ou ordre manuel ?)";
            Journal("position clôturée", $"sortie {exit} par {by}, résultat {pnl:+#,##0;-#,##0;0} $, jour {_dayPnl:+#,##0;-#,##0;0} $");
            if (!comment.StartsWith(Tag)) _status = $"Trade fermé par un ordre hors bot ({comment}) à {exit}";
            if (_dayPnl <= -BotMaxDailyLoss) _halt = $"perte du jour {_dayPnl:#,##0} $ ≥ limite {BotMaxDailyLoss:#,##0} $";
            else if (BotMaxDailyProfit > 0 && _dayPnl >= BotMaxDailyProfit) _halt = $"gain du jour {_dayPnl:#,##0} $ ≥ objectif {BotMaxDailyProfit:#,##0} $";
            if (_halt != "") _status = "Bot arrêté pour la journée : " + _halt;
        }

        protected override void OnPositionChanged(Position position)
        {
            base.OnPositionChanged(position);
            if (!BotActive || !_planActive) return;
            lock (_lock)
            {
                decimal vol = position?.Volume ?? 0m;
                if (vol != 0m && !_bracketsPlaced)
                {
                    if (!AccountOk(out var why)) { Journal("ERREUR", why); FlattenNow("compte non autorisé"); return; }
                    int d = vol > 0 ? 1 : -1;
                    if (d != (int)_planSide) { Journal("ERREUR", "position dans le mauvais sens"); FlattenNow("position inattendue"); return; }
                    _entryAvg = position.AveragePrice > 0 ? position.AveragePrice : _lastFillPrice;
                    decimal stop = Round(_entryAvg - d * _planRiskTicks * Tick);
                    decimal target = Round(_entryAvg + d * _planRiskTicks * _cfg.TargetR * Tick);
                    decimal last = TradingManager?.Security?.LastTradePrice ?? _entryAvg;
                    if ((d > 0 && last <= stop) || (d < 0 && last >= stop)) { Journal("ERREUR", "prix déjà au-delà du stop après l'entrée"); FlattenNow("prix au-delà du stop"); return; }
                    PlaceBrackets(d, Math.Abs(vol), stop, target);
                }
                else if (vol == 0m && _bracketsPlaced)
                {
                    CancelBotOrders();
                    _planActive = false; _bracketsPlaced = false;
                    // le prix de sortie vient de l'exécution qui a fermé la position (elle peut arriver après cet événement)
                    if (_fillSeq > _entrySeq && _lastFillDir == ExitDir) FinishClose(_lastFillPrice, _lastFillComment);
                    else _exitPending = true;
                }
            }
        }

        protected override void OnOrderRegisterFailed(Order order, string message)
        {
            base.OnOrderRegisterFailed(order, message);
            if (order?.Comment == null || !order.Comment.StartsWith(Tag)) return;
            Journal("ORDRE REFUSÉ", $"{order.Comment} : {message}");
            lock (_lock)
            {
                if (order.Comment.EndsWith("_ENTREE")) { _planActive = false; _status = "Entrée refusée : " + message; }
                else FlattenNow("ordre de protection refusé");
            }
        }

        // ------------------------------------------------------------------ ordres
        private void PlaceBrackets(int d, decimal qty, decimal stop, decimal target)
        {
            string oco = Tag + "_" + Guid.NewGuid().ToString("N")[..10];
            var exitDir = d > 0 ? OrderDirections.Sell : OrderDirections.Buy;
            _stopOrder = new Order { Portfolio = TradingManager.Portfolio, Security = TradingManager.Security, Direction = exitDir, Type = OrderTypes.Stop, TriggerPrice = stop, QuantityToFill = qty, OCOGroup = oco, Comment = Tag + "_SL" };
            _targetOrder = new Order { Portfolio = TradingManager.Portfolio, Security = TradingManager.Security, Direction = exitDir, Type = OrderTypes.Limit, Price = target, QuantityToFill = qty, OCOGroup = oco, Comment = Tag + "_TP" };
            _bracketsPlaced = true; _entrySeq = _fillSeq; _exitPending = false;
            _ = TradingManager.OpenOrderAsync(_stopOrder, false, false, false);
            _ = TradingManager.OpenOrderAsync(_targetOrder, false, false, false);
            _status = $"En position {(d > 0 ? "LONG" : "SHORT")} {qty} @ {_entryAvg} · SL {stop} · TP {target}";
            Journal("protection posée", $"entrée {_entryAvg}, SL {stop}, TP {target}, OCO {oco}");
        }

        private System.Collections.Generic.IEnumerable<Order> ActiveBotOrders()
        {
            var orders = TradingManager?.Orders;
            if (orders == null) return Enumerable.Empty<Order>();
            return orders.Where(o => o != null && o.State == OrderStates.Active && o.Comment != null && o.Comment.StartsWith(Tag)).ToList();
        }

        private void CancelBotOrders()
        {
            foreach (var o in ActiveBotOrders())
                _ = TradingManager.CancelOrderAsync(o, false, false);
        }

        private void FlattenNow(string reason)
        {
            CancelBotOrders();
            var pos = TradingManager?.Position;
            if (pos != null && pos.Volume != 0m)
            {
                var o = new Order
                {
                    Portfolio = TradingManager.Portfolio,
                    Security = TradingManager.Security,
                    Direction = pos.Volume > 0 ? OrderDirections.Sell : OrderDirections.Buy,
                    Type = OrderTypes.Market,
                    QuantityToFill = Math.Abs(pos.Volume),
                    Comment = Tag + "_SORTIE"
                };
                _ = TradingManager.OpenOrderAsync(o, false, false, false);
            }
            _status = "Sortie au marché : " + reason;
            Journal("sortie au marché", reason);
        }

        // ------------------------------------------------------------------ journal et affichage
        private void Journal(string what, string detail)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ATAS", "NqTrading");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, "bot_journal.csv");
                if (!File.Exists(file)) File.WriteAllText(file, "heure_locale;compte;evenement;detail\n");
                File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss};{TradingManager?.Portfolio?.AccountID};{what};{detail.Replace(';', ',')}\n");
            }
            catch { }
        }

        protected override void OnRender(RenderContext context, DrawingLayouts layout)
        {
            base.OnRender(context, layout);
            if (Container == null) return;
            try
            {
                var font = new RenderFont("Arial", 9, FontStyle.Bold);
                int x = Container.Region.Left + 8;
                int h = context.MeasureString("▶ PLAY", font).Height + 8;
                int y = Container.Region.Bottom - h - 12;

                // Boutons PLAY / STOP
                var pz = context.MeasureString("▶ PLAY", font);
                _playRect = new Rectangle(x, y, pz.Width + 16, h);
                context.FillRectangle(BotActive ? Color.FromArgb(230, 30, 150, 60) : Color.FromArgb(170, 40, 90, 50), _playRect);
                context.DrawRectangle(new RenderPen(BotActive ? Color.White : Color.FromArgb(200, 120, 200, 140), BotActive ? 2 : 1), _playRect);
                context.DrawString("▶ PLAY", font, Color.White, _playRect.X + 8, _playRect.Y + 4);

                var sz2 = context.MeasureString("■ STOP", font);
                _stopRect = new Rectangle(_playRect.Right + 6, y, sz2.Width + 16, h);
                context.FillRectangle(!BotActive ? Color.FromArgb(230, 170, 35, 35) : Color.FromArgb(170, 100, 40, 40), _stopRect);
                context.DrawRectangle(new RenderPen(!BotActive ? Color.White : Color.FromArgb(200, 220, 140, 140), !BotActive ? 2 : 1), _stopRect);
                context.DrawString("■ STOP", font, Color.White, _stopRect.X + 8, _stopRect.Y + 4);

                if (!BotShowStatus) return;
                string txt = "BOT NQ PRO · " + _status;
                var sz = context.MeasureString(txt, font);
                var r = new Rectangle(_stopRect.Right + 10, y, sz.Width + 12, h);
                bool live = BotActive && (_status.StartsWith("Bot actif") || _status.StartsWith("En position") || _status.StartsWith("Entrée"));
                context.FillRectangle(live ? Color.FromArgb(150, 20, 90, 40) : Color.FromArgb(150, 90, 30, 30), r);
                context.DrawString(txt, font, Color.White, r.X + 6, r.Y + 4);
            }
            catch { }
        }

        public override bool ProcessMouseClick(RenderControlMouseEventArgs e)
        {
            if (e.Button == RenderControlMouseButtons.Left)
            {
                var pt = e.Location;
                if (_playRect.Contains(pt))
                {
                    BotActive = true;
                    _status = !AccountOk(out var why) ? "Bot bloqué : " + why
                        : AtasAutoBrackets(out var auto) ? "Bot bloqué : " + auto
                        : $"Bot actif sur {Where()} · en attente d'un signal";
                    Journal("PLAY", _status);
                    RedrawChart();
                    return true;
                }
                if (_stopRect.Contains(pt))
                {
                    BotActive = false;
                    lock (_lock)
                    {
                        var pos = TradingManager?.Position;
                        if (_planActive && pos != null && pos.Volume != 0m) FlattenNow("bouton STOP");
                        else CancelBotOrders();
                        _planActive = false; _bracketsPlaced = false;
                    }
                    _status = "Bot arrêté (bouton STOP)";
                    Journal("STOP", "bot arrêté par l'utilisateur");
                    RedrawChart();
                    return true;
                }
            }
            return base.ProcessMouseClick(e);
        }
    }
}
