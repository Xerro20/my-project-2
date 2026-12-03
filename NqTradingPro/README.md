# Onglet « Nq Trading » — environnement pro pour le NQ (ATAS X)

Périmètre : uniquement l'onglet **Nq Trading** de l'espace « Espace de travail TETS BOT ES ».
Les onglets NQ OrderFlow Bot V2, ES BOT LIVE, COMPTES, NEWS et ES BOT TEST ne sont pas modifiés.
Compte : **ATAS Sim** (aucun ordre Live). Chart Trader reste désactivé sur ce graphique.

## Disposition cible (écran 16:9)

```
+-------------------------------+------------------+-----------+
| 1. NQ 5 min chandeliers       | 2. NQ footprint  | 4. Smart  |
|   + NQ Pro Entrée/Sortie      |   1 min Bid×Ask  |    DOM    |
|   + Profil de volume séance   |   + Cluster      |           |
|   + VWAP RTH / niveaux veille |     Search       +-----------+
+-------------------------------+------------------+ 5. Smart  |
| 3. NQ 15 min (contexte)       | 6. Delta cumulé  |    Tape   |
|   + profil composite 5 jours  |    (panneau)     |           |
+-------------------------------+------------------+-----------+
```

## Fenêtres et réglages

1. **Graphique principal NQ M5** (le graphique déjà présent dans l'onglet)
   - Indicateur **NQ Pro Entrée/Sortie + Backtest** (catégorie « NQ Trading »).
   - Profil de volume de la séance (déjà présent) avec VAH / VAL / POC.
   - Daily Lines : haut, bas, clôture de la veille ; range overnight (18 h–9 h 30 ET).
   - Chargez **20 à 60 jours** (Paramètres du graphique > Jours à charger) pour que le backtest ait de la matière.
2. **Footprint NQ 1 min** en mode Bid × Ask, coloration par delta, POC de barre visible.
   - **Cluster Search** : volume ≥ 2× la moyenne des 20 dernières barres au niveau de prix, alerte sonore. Calibrer le seuil en replay (aucune source fiable ne donne de valeur NQ).
   - **Imbalance** à 300 % (diagonale), 3 niveaux empilés = zone.
3. **NQ 15 min** pour le contexte : tendance, profil composite 5 jours, HVN/LVN.
4. **Smart DOM NQ** (compte ATAS Sim) : afficher la liquidité et le volume exécuté par niveau ; observer si les offres sont consommées, retirées ou réapprovisionnées.
5. **Smart Tape NQ** : filtre de taille minimale à 2–3× la taille moyenne d'un trade, gros acheteurs/vendeurs surlignés.
6. **Delta cumulé** (panneau sous le footprint) : divergences prix/delta à analyser, jamais un signal seul.

Activer le **réticule global** (global crosshair) pour synchroniser M5, M1 et M15 sur la même bougie.

## Routine de séance

- Avant 9 h 30 ET : noter les annonces (CPI, emploi, FOMC, résultats des grandes valeurs du Nasdaq-100), marquer haut/bas de la veille, range overnight, VAH/VAL/POC.
- Limite de perte journalière fixée avant la séance (l'indicateur s'arrête après 2 pertes par défaut).
- NQ : 0,25 pt = 1 tick = 5 $ ; 20 $ par point. MNQ : 0,50 $ par tick. Commencer en MNQ pour tester.
- Exiger au moins 2R ; ne pas resserrer un stop juste pour réduire le risque en dollars.
- Répéter en **Market Replay** : noter la décision avant de voir la suite.

## L'indicateur « NQ Pro Entrée/Sortie + Backtest »

- **Setup principal (actif)** : repli sur la VWAP RTH ou l'EMA 9 dans une tendance (EMA 9 > EMA 21, VWAP montante), barre de rejet qui clôture du bon côté avec un delta ≥ 10 % du volume et un volume ≥ 0,8× la moyenne. Pas d'entrée à plus de 1,5 ATR de la VWAP.
- **Cassure de l'opening range 9 h 30–9 h 45 (désactivée par défaut)** : une étude QuantConnect pré-enregistrée trouve que l'ORB sur le Nasdaq-100 échoue hors échantillon (2015–2019). À n'activer que pour la tester.
- **Sorties** : stop sous/sur la barre du signal (+2 ticks, entre 12 et 80 ticks), objectif 2R, stop au point mort à +1R, sortie si clôture de l'autre côté de l'EMA 21, clôture forcée à 15 h 55 ET.
- **Backtest** : entrée à l'ouverture de la barre suivante, 1 tick de slippage par côté, 4 $ de commission aller-retour, stop compté en premier si stop et objectif sont touchés dans la même barre. Tableau de stats en haut à gauche du graphique et export CSV dans `Documents\ATAS\NqTrading\`.
- L'indicateur **n'envoie aucun ordre**.

### Installer la DLL

1. Bots arrêtés, copier `NqTradingPro.dll` dans `%APPDATA%\ATAS X\Indicators\` (ATAS X recharge alors toutes les bibliothèques d'indicateurs).
2. Sur le graphique de l'onglet Nq Trading : Indicateurs > catégorie « NQ Trading » > « NQ Pro Entrée/Sortie + Backtest ».

## Sources

- ATAS, guide order flow NQ : https://atas.net/blog/nq-futures-order-flow-guide/
- ATAS, optimiser l'espace de travail : https://start.atas.net/step-2.-explore-your-workspace/optimizing-your-workspace
- TradingToolsHub (blog tiers, chiffres non sourcés) : https://tradingtoolshub.com/blog/atas-setup-guide-2026/ et https://tradingtoolshub.com/blog/atas-tips-and-tricks/
- QuantConnect, ORB sur Nasdaq-100 hors échantillon : https://www.quantconnect.com/forum/discussion/21814/opening-range-breakout-on-nasdaq-100-futures-pre-registered-replicated-with-real-orders-failed-out-of-sample/
