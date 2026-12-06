// =====================================================================================
//  MCD_FadePDL_PDH.cs
//  Strategia AUTONOMA per Quantower — MCD (Micro CAD/USD, CME)
// =====================================================================================
//
//  COSA FA (logica validata nella nostra analisi, verificata anche su dati tick reali):
//
//  Ogni giorno di trading (definito 22:00 UTC -> 22:00 UTC) calcola il minimo (PDL) e il
//  massimo (PDH) del giorno precedente e piazza:
//
//   LONG (fade del minimo — si compra la rottura al ribasso scommettendo sul rimbalzo):
//     prezzo = PDL - OffsetLong ticks | Take Profit = TpLong ticks | Stop Loss = SlLong ticks
//     Default validati: offset 17 / TP 10 / SL 20
//
//   SHORT combo (fade del massimo — si vende la rottura al rialzo, DUE take-profit sullo
//   stesso ingresso, con stop condiviso — esattamente come validato nel backtest):
//     prezzo = PDH + OffsetShort ticks
//     Gamba corta 1: quantita' QuantityShort1, Take Profit = TpShort1 ticks
//     Gamba corta 2: quantita' QuantityShort2, Take Profit = TpShort2 ticks
//     Stop Loss CONDIVISO (unico ordine, quantita' piena) = SlShort ticks
//     Default validati: offset 10 / TP1 15 / TP2 25 / SL 15 (per entrambe le gambe)
//
//   Nel backtest questa combinazione e' stata modellata come UN ingresso, con la gamba 1
//   che chiude prima (TP piu' vicino) e la gamba 2 che resta aperta con lo stesso Stop
//   Loss finche' non tocca il proprio TP piu' lontano o lo stesso SL. Qui lo replichiamo
//   con UNA sola posizione (quantita' totale = QuantityShort1+QuantityShort2), DUE ordini
//   limite di Take Profit (uno per ciascuna quantita' parziale) e UN solo ordine Stop per
//   la quantita' PIENA, marcato REDUCE_ONLY — se una gamba TP si riempie parzialmente, lo
//   stop residuo chiudera' automaticamente solo cio' che resta aperto (comportamento
//   standard di un ordine reduce-only). Verifica comunque questo comportamento in demo
//   prima di usarlo con soldi veri.
//
//  FILTRI: nessun filtro orario ne' time-stop nel backtest validato (a differenza di
//  M6E) — gli ordini restano armati per l'intera giornata di trading e vengono
//  ri-piazzati ogni giorno con il nuovo PDL/PDH.
//
//  IMPORTANTE — LEGGERE PRIMA DI ANDARE LIVE (vedi anche M6E_FadePDL_Dual.cs):
//   1) DRY RUN (default TRUE): nessun ordine reale, solo log. Verifica per un paio di
//      giorni prima di disattivarlo.
//   2) Prova prima su un account demo/simulato.
//   3) Le quantita' sono parametri manuali, non calcolate dal rischio account.
//   4) Controlla ogni tanto a mano il pannello Orders per assicurarti che non restino
//      ordini "orfani" (SL o TP non cancellati correttamente).
//
// =====================================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Timers;
using TradingPlatform.BusinessLayer;

namespace MCD_FadePDL_PDH
{
    public sealed class MCD_FadePDL_PDH : Strategy, ICurrentSymbol, ICurrentAccount
    {
        // ------------------------------------------------------------------ INPUT PARAMS

        [InputParameter("Symbol", 0)]
        public Symbol CurrentSymbol { get; set; }

        [InputParameter("Account", 1)]
        public Account CurrentAccount { get; set; }

        [InputParameter("DRY RUN (solo log, nessun ordine reale)", 2)]
        public bool DryRun { get; set; }

        // ---- LONG ----
        [InputParameter("LONG - abilitata", 10)]
        public bool LongEnabled { get; set; }

        [InputParameter("LONG - Offset PDL (units 0.0001; 6C = 2 ticks)", 11, 0, 100000, 1, 0)]
        public int OffsetLong { get; set; }

        [InputParameter("LONG - TP (units 0.0001)", 12, 1, 100000, 1, 0)]
        public int TpLong { get; set; }

        [InputParameter("LONG - SL (units 0.0001)", 13, 1, 100000, 1, 0)]
        public int SlLong { get; set; }

        [InputParameter("LONG - Quantity (contratti)", 14, 1, 100000, 1, 0)]
        public double QuantityLong { get; set; }

        // ---- SHORT combo ----
        [InputParameter("SHORT - abilitata", 20)]
        public bool ShortEnabled { get; set; }

        [InputParameter("SHORT - Offset PDH (units 0.0001)", 21, 0, 100000, 1, 0)]
        public int OffsetShort { get; set; }

        [InputParameter("SHORT - TP1 (units 0.0001)", 22, 1, 100000, 1, 0)]
        public int TpShort1 { get; set; }

        [InputParameter("SHORT - Quantity gamba 1 (contratti)", 23, 1, 100000, 1, 0)]
        public double QuantityShort1 { get; set; }

        [InputParameter("SHORT - TP2 (units 0.0001)", 24, 1, 100000, 1, 0)]
        public int TpShort2 { get; set; }

        [InputParameter("SHORT - Quantity gamba 2 (contratti)", 25, 1, 100000, 1, 0)]
        public double QuantityShort2 { get; set; }

        [InputParameter("SHORT - SL (units 0.0001)", 26, 1, 100000, 1, 0)]
        public int SlShort { get; set; }

        [InputParameter("Confine giornata di trading (ora UTC in cui inizia il nuovo giorno)", 30, 0, 23, 1, 0)]
        public int DayBoundaryHourUtc { get; set; }

        [InputParameter("Giorni di storico da caricare all'avvio", 31, 1, 30, 1, 0)]
        public int HistoryLookbackDays { get; set; }

        [InputParameter("Consenti ordine opposto mentre una posizione e' aperta (solo account hedging)", 32)]
        public bool AllowOppositeOrderWhileOpen { get; set; }

        public override string[] MonitoringConnectionsIds => new[] { this.CurrentSymbol?.ConnectionId, this.CurrentAccount?.ConnectionId };

        // ------------------------------------------------------------------ STATO INTERNO

        private class LegState
        {
            public string Name;
            public string Tag;
            public bool IsShort;
            public int Offset;
            public double QuantityTotal;

            public bool ArmedToday;
            public double PendingEntryPrice;
            public bool HasPendingOrder;

            public Position OpenPosition;
            public bool BracketPlaced;
        }

        private readonly object sync = new object();

        private HistoricalData hd;
        private DateTime currentDayKey;
        private double dayHigh, dayLow;
        private double? prevDayLow, prevDayHigh;
        private bool dayInitialized;

        private LegState legLong;
        private LegState legShort;

        private string entryLimitOrderTypeId;
        private string closeStopOrderTypeId;
        private string closeLimitOrderTypeId;

        private System.Timers.Timer timer;

        // ------------------------------------------------------------------ CTOR

        public MCD_FadePDL_PDH()
            : base()
        {
            this.Name = "QR — CAD Fade PDL/PDH (6C/MCD)";
            this.Description = "Long fade del minimo (PDL) + Short combo fade del massimo (PDH, doppio TP) su MCD.";

            // Safety first: a newly added instance must never submit an order.
            // Switch this to false only after the strategy has been observed on
            // the intended DEMO account and its PDL/PDH levels are verified.
            this.DryRun = true;

            this.LongEnabled = true;
            this.OffsetLong = 17; this.TpLong = 10; this.SlLong = 20; this.QuantityLong = 1;

            this.ShortEnabled = true;
            this.OffsetShort = 10;
            this.TpShort1 = 15; this.QuantityShort1 = 1;
            this.TpShort2 = 25; this.QuantityShort2 = 1;
            this.SlShort = 15;

            this.DayBoundaryHourUtc = 22;
            this.HistoryLookbackDays = 5;
            this.AllowOppositeOrderWhileOpen = false;
        }

        // ------------------------------------------------------------------ LIFECYCLE

        protected override void OnRun()
        {
            if (this.CurrentSymbol != null && this.CurrentSymbol.State == BusinessObjectState.Fake)
                this.CurrentSymbol = Core.Instance.GetSymbol(this.CurrentSymbol.CreateInfo());

            if (this.CurrentSymbol == null)
            {
                this.Log("Parametri non validi: Symbol non specificato.", StrategyLoggingLevel.Error);
                return;
            }

            if (this.CurrentAccount != null && this.CurrentAccount.State == BusinessObjectState.Fake)
                this.CurrentAccount = Core.Instance.GetAccount(this.CurrentAccount.CreateInfo());

            if (this.CurrentAccount == null)
            {
                this.Log("Parametri non validi: Account non specificato.", StrategyLoggingLevel.Error);
                return;
            }

            if (this.CurrentSymbol.ConnectionId != this.CurrentAccount.ConnectionId)
            {
                this.Log("Parametri non validi: Symbol e Account su connessioni diverse.", StrategyLoggingLevel.Error);
                return;
            }

            if (Math.Abs(this.CurrentSymbol.TickSize - 0.0001) > 1e-10 &&
                Math.Abs(this.CurrentSymbol.TickSize - 0.00005) > 1e-10)
            {
                this.Log("Tick size incompatibile: seleziona un contratto CAD MCD o 6C.", StrategyLoggingLevel.Error);
                return;
            }

            this.entryLimitOrderTypeId = this.CurrentSymbol.GetAlowedOrderTypes(OrderTypeUsage.Order)
                .FirstOrDefault(x => x.Behavior == OrderTypeBehavior.Limit)?.Id;
            this.closeStopOrderTypeId = this.CurrentSymbol.GetAlowedOrderTypes(OrderTypeUsage.CloseOrder)
                .FirstOrDefault(x => x.Behavior == OrderTypeBehavior.Stop)?.Id;
            this.closeLimitOrderTypeId = this.CurrentSymbol.GetAlowedOrderTypes(OrderTypeUsage.CloseOrder)
                .FirstOrDefault(x => x.Behavior == OrderTypeBehavior.Limit)?.Id;

            if (string.IsNullOrEmpty(this.entryLimitOrderTypeId) || string.IsNullOrEmpty(this.closeStopOrderTypeId) || string.IsNullOrEmpty(this.closeLimitOrderTypeId))
            {
                this.Log("Impossibile trovare i tipi ordine necessari su questa connessione.", StrategyLoggingLevel.Error);
                return;
            }

            this.legLong = new LegState { Name = "LONG", Tag = "MCD_PDL_LONG", IsShort = false, Offset = this.OffsetLong, QuantityTotal = this.QuantityLong };
            this.legShort = new LegState { Name = "SHORT", Tag = "MCD_PDH_SHORT", IsShort = true, Offset = this.OffsetShort, QuantityTotal = this.QuantityShort1 + this.QuantityShort2 };

            this.hd = this.CurrentSymbol.GetHistory(Period.MIN1, this.CurrentSymbol.HistoryType, Core.Instance.TimeUtils.DateTimeUtcNow.AddDays(-this.HistoryLookbackDays));

            if (this.hd == null || this.hd.Count < 2)
            {
                this.Log("Storico 1 minuto insufficiente per calcolare PDL/PDH. Riprova piu' tardi o aumenta i giorni di lookback.", StrategyLoggingLevel.Error);
                return;
            }

            this.BootstrapDayAccumulators();

            this.hd.NewHistoryItem += this.Hd_NewHistoryItem;
            Core.Instance.PositionAdded += this.Core_PositionAdded;
            Core.Instance.PositionRemoved += this.Core_PositionRemoved;

            this.timer = new System.Timers.Timer(15000);
            this.timer.Elapsed += this.Timer_Elapsed;
            this.timer.AutoReset = true;
            this.timer.Start();

            this.Log($"Strategia avviata. DryRun={this.DryRun}. PDL={this.prevDayLow} PDH={this.prevDayHigh}. " +
                     $"LONG enabled={this.LongEnabled} (offset={this.OffsetLong} tp={this.TpLong} sl={this.SlLong} qty={this.QuantityLong}). " +
                     $"SHORT enabled={this.ShortEnabled} (offset={this.OffsetShort} tp1={this.TpShort1}/{this.QuantityShort1} tp2={this.TpShort2}/{this.QuantityShort2} sl={this.SlShort}).",
                     StrategyLoggingLevel.Trading);
        }

        protected override void OnStop()
        {
            this.CancelAllTaggedEntryOrders();
            if (this.timer != null)
            {
                this.timer.Stop();
                this.timer.Elapsed -= this.Timer_Elapsed;
                this.timer.Dispose();
                this.timer = null;
            }

            if (this.hd != null)
            {
                this.hd.NewHistoryItem -= this.Hd_NewHistoryItem;
                this.hd.Dispose();
                this.hd = null;
            }

            Core.Instance.PositionAdded -= this.Core_PositionAdded;
            Core.Instance.PositionRemoved -= this.Core_PositionRemoved;

            base.OnStop();
        }

        // ------------------------------------------------------------------ CALCOLO GIORNO DI TRADING

        private DateTime TradeDateKey(DateTime utcTime)
        {
            double shiftHours = 24 - this.DayBoundaryHourUtc;
            return utcTime.AddHours(shiftHours).Date;
        }

        private void BootstrapDayAccumulators()
        {
            lock (this.sync)
            {
                int n = this.hd.Count;
                this.dayHigh = double.MinValue;
                this.dayLow = double.MaxValue;
                this.dayInitialized = false;
                this.prevDayLow = null;
                this.prevDayHigh = null;

                // SeekOriginHistory.Begin: indice 0 = barra piu' vecchia.
                // Elaborazione rigorosamente cronologica; il codice originale
                // scorreva al contrario e poteva scegliere un PDL/PDH remoto.
                for (int offset = 0; offset < n - 1; offset++)
                {
                    var bar = (HistoryItemBar)this.hd[offset, SeekOriginHistory.Begin];
                    var key = this.TradeDateKey(bar.TimeLeft);

                    if (!this.dayInitialized)
                    {
                        this.currentDayKey = key;
                        this.dayInitialized = true;
                    }

                    if (key != this.currentDayKey)
                    {
                        this.prevDayLow = this.dayLow;
                        this.prevDayHigh = this.dayHigh;
                        this.currentDayKey = key;
                        this.dayHigh = double.MinValue;
                        this.dayLow = double.MaxValue;
                    }

                    this.dayHigh = Math.Max(this.dayHigh, bar.High);
                    this.dayLow = Math.Min(this.dayLow, bar.Low);
                }
            }
        }

        private void Hd_NewHistoryItem(object sender, HistoryEventArgs e)
        {
            try
            {
                if (this.hd == null || this.hd.Count < 2)
                    return;

                var closedBar = (HistoryItemBar)this.hd[1];

                lock (this.sync)
                {
                    var key = this.TradeDateKey(closedBar.TimeLeft);

                    if (!this.dayInitialized)
                    {
                        this.currentDayKey = key;
                        this.dayHigh = closedBar.High;
                        this.dayLow = closedBar.Low;
                        this.dayInitialized = true;
                        return;
                    }

                    if (key != this.currentDayKey)
                    {
                        this.prevDayLow = this.dayLow;
                        this.prevDayHigh = this.dayHigh;
                        this.currentDayKey = key;
                        this.dayHigh = closedBar.High;
                        this.dayLow = closedBar.Low;

                        this.legLong.ArmedToday = false;
                        this.legShort.ArmedToday = false;

                        this.Log($"Nuovo giorno di trading ({key:yyyy-MM-dd}). PDL={this.prevDayLow} PDH={this.prevDayHigh}.", StrategyLoggingLevel.Trading);

                        this.CancelStalePendingOrders(this.legLong);
                        this.CancelStalePendingOrders(this.legShort);
                    }
                    else
                    {
                        this.dayHigh = Math.Max(this.dayHigh, closedBar.High);
                        this.dayLow = Math.Min(this.dayLow, closedBar.Low);
                    }
                }
            }
            catch (Exception ex)
            {
                this.Log($"Errore in Hd_NewHistoryItem: {ex.Message}", StrategyLoggingLevel.Error);
            }
        }

        // ------------------------------------------------------------------ TIMER: ARMA GLI INGRESSI DI GIORNATA

        private void Timer_Elapsed(object sender, ElapsedEventArgs e)
        {
            try
            {
                lock (this.sync)
                {
                    if (this.LongEnabled && this.legLong.OpenPosition == null && !this.legLong.ArmedToday && this.prevDayLow.HasValue)
                    {
                        this.PlaceLongEntry();
                        this.legLong.ArmedToday = true;
                    }

                    if (this.ShortEnabled && this.legShort.OpenPosition == null && !this.legShort.ArmedToday && this.prevDayHigh.HasValue)
                    {
                        this.PlaceShortEntry();
                        this.legShort.ArmedToday = true;
                    }
                }
            }
            catch (Exception ex)
            {
                this.Log($"Errore in Timer_Elapsed: {ex.Message}", StrategyLoggingLevel.Error);
            }
        }

        // ------------------------------------------------------------------ PIAZZAMENTO INGRESSI

        // Research distances are units of .0001, independently of whether the
        // selected contract is MCD (.0001 exchange tick) or 6C (.00005).
        private const double ResearchPriceUnit = 0.0001;
        private double NativeTicks(int researchUnits) => researchUnits * ResearchPriceUnit / this.CurrentSymbol.TickSize;

        private void PlaceLongEntry()
        {
            var leg = this.legLong;
            double tick = ResearchPriceUnit;
            double price = this.CurrentSymbol.RoundPriceToTickSize(this.prevDayLow.Value - this.OffsetLong * tick);

            leg.PendingEntryPrice = price;
            leg.HasPendingOrder = true;

            this.Log($"[LONG] Armo BUY LIMIT a {price} (PDL={this.prevDayLow.Value} - {this.OffsetLong} ticks). Qty={leg.QuantityTotal}.", StrategyLoggingLevel.Trading);

            if (this.DryRun)
            {
                this.Log("[LONG] DRY RUN: nessun ordine reale inviato.", StrategyLoggingLevel.Trading);
                return;
            }

            string comment = $"{leg.Tag}_{this.currentDayKey:yyyyMMdd}";
            Order existing = this.FindEntryOrder(comment);
            if (existing != null)
            {
                leg.PendingEntryPrice = existing.Price;
                leg.HasPendingOrder = true;
                this.Log($"[LONG] Ordine esistente recuperato: {existing.Price}.",
                         StrategyLoggingLevel.Trading);
                return;
            }

            var result = Core.Instance.PlaceOrder(new PlaceOrderRequestParameters
            {
                Symbol = this.CurrentSymbol,
                Account = this.CurrentAccount,
                Side = Side.Buy,
                OrderTypeId = this.entryLimitOrderTypeId,
                Price = price,
                Quantity = leg.QuantityTotal,
                TimeInForce = TimeInForce.Day,
                Comment = comment,
                StopLoss = SlTpHolder.CreateSL(
                    this.NativeTicks(this.SlLong), PriceMeasurement.Offset, false, leg.QuantityTotal),
                TakeProfit = SlTpHolder.CreateTP(
                    this.NativeTicks(this.TpLong), PriceMeasurement.Offset, leg.QuantityTotal),
            });

            if (result.Status == TradingOperationResultStatus.Failure)
            {
                this.Log($"[LONG] Ordine di ingresso rifiutato: {result.Message}", StrategyLoggingLevel.Error);
                leg.HasPendingOrder = false;
            }
        }

        private void PlaceShortEntry()
        {
            var leg = this.legShort;
            double tick = ResearchPriceUnit;
            double price = this.CurrentSymbol.RoundPriceToTickSize(this.prevDayHigh.Value + this.OffsetShort * tick);

            leg.PendingEntryPrice = price;
            leg.HasPendingOrder = true;

            this.Log($"[SHORT] Armo SELL LIMIT a {price} (PDH={this.prevDayHigh.Value} + {this.OffsetShort} ticks). Qty totale={leg.QuantityTotal} ({this.QuantityShort1}+{this.QuantityShort2}).", StrategyLoggingLevel.Trading);

            if (this.DryRun)
            {
                this.Log("[SHORT] DRY RUN: nessun ordine reale inviato.", StrategyLoggingLevel.Trading);
                return;
            }

            string comment = $"{leg.Tag}_{this.currentDayKey:yyyyMMdd}";
            Order existing = this.FindEntryOrder(comment);
            if (existing != null)
            {
                leg.PendingEntryPrice = existing.Price;
                leg.HasPendingOrder = true;
                this.Log($"[SHORT] Ordine esistente recuperato: {existing.Price}.",
                         StrategyLoggingLevel.Trading);
                return;
            }

            var request = new PlaceOrderRequestParameters
            {
                Symbol = this.CurrentSymbol,
                Account = this.CurrentAccount,
                Side = Side.Sell,
                OrderTypeId = this.entryLimitOrderTypeId,
                Price = price,
                Quantity = leg.QuantityTotal,
                TimeInForce = TimeInForce.Day,
                Comment = comment,
            };
            request.StopLossItems.Add(SlTpHolder.CreateSL(
                this.NativeTicks(this.SlShort), PriceMeasurement.Offset, false, leg.QuantityTotal));
            request.TakeProfitItems.Add(SlTpHolder.CreateTP(
                this.NativeTicks(this.TpShort1), PriceMeasurement.Offset, this.QuantityShort1));
            request.TakeProfitItems.Add(SlTpHolder.CreateTP(
                this.NativeTicks(this.TpShort2), PriceMeasurement.Offset, this.QuantityShort2));
            var result = Core.Instance.PlaceOrder(request);

            if (result.Status == TradingOperationResultStatus.Failure)
            {
                this.Log($"[SHORT] Ordine di ingresso rifiutato: {result.Message}", StrategyLoggingLevel.Error);
                leg.HasPendingOrder = false;
            }
        }

        private void CancelStalePendingOrders(LegState leg)
        {
            if (!leg.HasPendingOrder || leg.OpenPosition != null)
                return;

            leg.HasPendingOrder = false;

            if (this.DryRun)
                return;

            var stale = Core.Instance.Orders
                .Where(o => o.Symbol == this.CurrentSymbol && o.Account == this.CurrentAccount
                            && o.Comment != null && o.Comment.StartsWith(leg.Tag, StringComparison.Ordinal)
                            && string.IsNullOrEmpty(o.PositionId))
                .ToList();

            foreach (var o in stale)
            {
                var res = o.Cancel();
                if (res.Status == TradingOperationResultStatus.Failure)
                    this.Log($"[{leg.Name}] Cancellazione ordine inevaso fallita: {res.Message}", StrategyLoggingLevel.Error);
                else
                    this.Log($"[{leg.Name}] Ordine di ingresso inevaso cancellato ({o.Price}).", StrategyLoggingLevel.Trading);
            }
        }

        // ------------------------------------------------------------------ GESTIONE POSIZIONI (fill / bracket / cleanup)

        private void Core_PositionAdded(Position position)
        {
            try
            {
                if (position.Symbol != this.CurrentSymbol || position.Account != this.CurrentAccount)
                    return;

                lock (this.sync)
                {
                    foreach (var leg in new[] { this.legLong, this.legShort })
                    {
                        if (leg.OpenPosition != null || !leg.HasPendingOrder)
                            continue;

                        bool tagged = position.Comment != null &&
                                      position.Comment.StartsWith(leg.Tag, StringComparison.Ordinal);
                        if (tagged || Math.Abs(position.OpenPrice - leg.PendingEntryPrice) < this.CurrentSymbol.TickSize * 1.5)
                        {
                            leg.OpenPosition = position;
                            leg.HasPendingOrder = false;
                            leg.BracketPlaced = true; // bracket was attached to entry

                            this.Log($"[{leg.Name}] Posizione aperta a {position.OpenPrice} (qty={position.Quantity}); bracket allegato all'ingresso.", StrategyLoggingLevel.Trading);

                            if (!this.AllowOppositeOrderWhileOpen)
                                this.CancelStalePendingOrders(leg.IsShort ? this.legLong : this.legShort);
                            return;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                this.Log($"Errore in Core_PositionAdded: {ex.Message}", StrategyLoggingLevel.Error);
            }
        }

        private void PlaceLongBracket(LegState leg, Position position)
        {
            if (leg.BracketPlaced)
                return;
            leg.BracketPlaced = true;

            double tick = ResearchPriceUnit;
            double slPrice = this.CurrentSymbol.RoundPriceToTickSize(position.OpenPrice - this.SlLong * tick);
            double tpPrice = this.CurrentSymbol.RoundPriceToTickSize(position.OpenPrice + this.TpLong * tick);

            this.Log($"[LONG] Bracket: SL={slPrice} TP={tpPrice}.", StrategyLoggingLevel.Trading);

            if (this.DryRun)
            {
                this.Log("[LONG] DRY RUN: nessun ordine di SL/TP reale inviato.", StrategyLoggingLevel.Trading);
                return;
            }

            var reduceOnly = new List<SettingItem> { new SettingItemBoolean(OrderType.REDUCE_ONLY, true) };

            var slResult = Core.Instance.PlaceOrder(new PlaceOrderRequestParameters
            {
                Symbol = this.CurrentSymbol,
                Account = this.CurrentAccount,
                Side = Side.Sell,
                Quantity = position.Quantity,
                PositionId = position.Id,
                OrderTypeId = this.closeStopOrderTypeId,
                TriggerPrice = slPrice,
                AdditionalParameters = reduceOnly,
            });
            if (slResult.Status == TradingOperationResultStatus.Failure)
                this.Log($"[LONG] Piazzamento STOP LOSS fallito: {slResult.Message}", StrategyLoggingLevel.Error);

            var tpResult = Core.Instance.PlaceOrder(new PlaceOrderRequestParameters
            {
                Symbol = this.CurrentSymbol,
                Account = this.CurrentAccount,
                Side = Side.Sell,
                Quantity = position.Quantity,
                PositionId = position.Id,
                OrderTypeId = this.closeLimitOrderTypeId,
                Price = tpPrice,
                AdditionalParameters = reduceOnly,
            });
            if (tpResult.Status == TradingOperationResultStatus.Failure)
                this.Log($"[LONG] Piazzamento TAKE PROFIT fallito: {tpResult.Message}", StrategyLoggingLevel.Error);
        }

        // SHORT: un solo Stop Loss per la quantita' PIENA (reduce-only) + DUE Take Profit
        // a quantita' parziali (QuantityShort1 con TpShort1, QuantityShort2 con TpShort2).
        // Se il TP1 si riempie parzialmente, lo Stop Loss residuo (reduce-only) chiudera'
        // automaticamente solo la quantita' rimasta aperta quando/se scattera'.
        private void PlaceShortBracket(LegState leg, Position position)
        {
            if (leg.BracketPlaced)
                return;
            leg.BracketPlaced = true;

            double tick = ResearchPriceUnit;
            double slPrice = this.CurrentSymbol.RoundPriceToTickSize(position.OpenPrice + this.SlShort * tick);
            double tp1Price = this.CurrentSymbol.RoundPriceToTickSize(position.OpenPrice - this.TpShort1 * tick);
            double tp2Price = this.CurrentSymbol.RoundPriceToTickSize(position.OpenPrice - this.TpShort2 * tick);

            this.Log($"[SHORT] Bracket: SL={slPrice} (qty piena {position.Quantity}) | TP1={tp1Price} (qty {this.QuantityShort1}) | TP2={tp2Price} (qty {this.QuantityShort2}).", StrategyLoggingLevel.Trading);

            if (this.DryRun)
            {
                this.Log("[SHORT] DRY RUN: nessun ordine di SL/TP reale inviato.", StrategyLoggingLevel.Trading);
                return;
            }

            var reduceOnly = new List<SettingItem> { new SettingItemBoolean(OrderType.REDUCE_ONLY, true) };

            var slResult = Core.Instance.PlaceOrder(new PlaceOrderRequestParameters
            {
                Symbol = this.CurrentSymbol,
                Account = this.CurrentAccount,
                Side = Side.Buy,
                Quantity = position.Quantity,
                PositionId = position.Id,
                OrderTypeId = this.closeStopOrderTypeId,
                TriggerPrice = slPrice,
                AdditionalParameters = reduceOnly,
            });
            if (slResult.Status == TradingOperationResultStatus.Failure)
                this.Log($"[SHORT] Piazzamento STOP LOSS fallito: {slResult.Message}", StrategyLoggingLevel.Error);

            var tp1Result = Core.Instance.PlaceOrder(new PlaceOrderRequestParameters
            {
                Symbol = this.CurrentSymbol,
                Account = this.CurrentAccount,
                Side = Side.Buy,
                Quantity = this.QuantityShort1,
                PositionId = position.Id,
                OrderTypeId = this.closeLimitOrderTypeId,
                Price = tp1Price,
                AdditionalParameters = reduceOnly,
            });
            if (tp1Result.Status == TradingOperationResultStatus.Failure)
                this.Log($"[SHORT] Piazzamento TAKE PROFIT 1 fallito: {tp1Result.Message}", StrategyLoggingLevel.Error);

            var tp2Result = Core.Instance.PlaceOrder(new PlaceOrderRequestParameters
            {
                Symbol = this.CurrentSymbol,
                Account = this.CurrentAccount,
                Side = Side.Buy,
                Quantity = this.QuantityShort2,
                PositionId = position.Id,
                OrderTypeId = this.closeLimitOrderTypeId,
                Price = tp2Price,
                AdditionalParameters = reduceOnly,
            });
            if (tp2Result.Status == TradingOperationResultStatus.Failure)
                this.Log($"[SHORT] Piazzamento TAKE PROFIT 2 fallito: {tp2Result.Message}", StrategyLoggingLevel.Error);
        }

        private void Core_PositionRemoved(Position position)
        {
            try
            {
                lock (this.sync)
                {
                    foreach (var leg in new[] { this.legLong, this.legShort })
                    {
                        if (leg.OpenPosition == null || leg.OpenPosition.Id != position.Id)
                            continue;

                        this.Log($"[{leg.Name}] Posizione chiusa. Pulizia ordini residui (SL/TP orfani).", StrategyLoggingLevel.Trading);

                        if (!this.DryRun)
                        {
                            var leftover = Core.Instance.Orders.Where(o => o.PositionId == position.Id).ToList();
                            foreach (var o in leftover)
                            {
                                var res = o.Cancel();
                                if (res.Status == TradingOperationResultStatus.Failure)
                                    this.Log($"[{leg.Name}] Cancellazione ordine residuo fallita: {res.Message}", StrategyLoggingLevel.Error);
                            }
                        }

                        leg.OpenPosition = null;
                        leg.BracketPlaced = false;
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                this.Log($"Errore in Core_PositionRemoved: {ex.Message}", StrategyLoggingLevel.Error);
            }
        }

        private Order FindEntryOrder(string comment) => Core.Instance.Orders.FirstOrDefault(o =>
            o.Symbol == this.CurrentSymbol && o.Account == this.CurrentAccount &&
            string.Equals(o.Comment, comment, StringComparison.Ordinal) &&
            string.IsNullOrEmpty(o.PositionId));

        private void CancelAllTaggedEntryOrders()
        {
            if (this.DryRun || this.CurrentSymbol == null || this.CurrentAccount == null)
                return;
            var entries = Core.Instance.Orders.Where(o =>
                o.Symbol == this.CurrentSymbol && o.Account == this.CurrentAccount &&
                string.IsNullOrEmpty(o.PositionId) && o.Comment != null &&
                (o.Comment.StartsWith("MCD_PDL_LONG", StringComparison.Ordinal) ||
                 o.Comment.StartsWith("MCD_PDH_SHORT", StringComparison.Ordinal))).ToList();
            foreach (Order order in entries)
            {
                TradingOperationResult result = order.Cancel();
                if (result.Status == TradingOperationResultStatus.Failure)
                    this.Log($"Cancellazione ingresso {order.Id} fallita: {result.Message}",
                             StrategyLoggingLevel.Error);
            }
        }
    }
}
