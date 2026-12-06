using System;
using System.Collections.Generic;
using System.Linq;
using System.Timers;
using TradingPlatform.BusinessLayer;

namespace CVD_Reversal_M6E
{
    /// <summary>
    /// CVD_REVERSAL_M6E — versione live/autonoma per Quantower.
    ///
    /// Segnale, valutato alla chiusura di ogni ora completa 08:00-16:00 New York:
    ///   candela prezzo ribassista + volume delta aggressivo positivo.
    /// Long only. Due gambe indipendenti, massimo due slot per gamba.
    ///
    /// Gli SL/TP sono bracket allegati all'ordine di ingresso e sono espressi in TICK.
    /// La scadenza a 48 ore dei limit e' gestita dal processo Quantower: la piattaforma
    /// deve restare aperta e connessa affinche' la cancellazione avvenga puntualmente.
    /// </summary>
    public sealed class CvdReversalM6EStrategy : Strategy, ICurrentSymbol, ICurrentAccount
    {
        [InputParameter("M6E symbol", 0)]
        public Symbol CurrentSymbol { get; set; }

        [InputParameter("Account", 1)]
        public Account CurrentAccount { get; set; }

        [InputParameter("ARM REAL ORDERS", 2)]
        public bool ArmRealOrders { get; set; }

        [InputParameter("Contracts per trade", 3, 1, 1000, 1, 0)]
        public int ContractsPerTrade { get; set; }

        [InputParameter("Use risk sizing, split equally A/B", 4)]
        public bool UseRiskSizing { get; set; }

        [InputParameter("Risk budget per two-leg setup USD", 5, 1, 50000, 1, 0)]
        public double SetupRiskUsd { get; set; } = 500;

        [InputParameter("Round-trip cost USD per contract", 6, 0, 100, 0.1, 2)]
        public double RoundTripCostUsd { get; set; } = 1;

        [InputParameter("Normal ADR maximum (ticks)", 10, 1, 10000, 1, 0)]
        public double NormalAdrMaximumTicks { get; set; }

        [InputParameter("Dead-zone ADR maximum (ticks)", 11, 1, 10000, 1, 0)]
        public double DeadZoneAdrMaximumTicks { get; set; }

        [InputParameter("ADR completed sessions", 12, 2, 100, 1, 0)]
        public int AdrSessions { get; set; }

        [InputParameter("Normal SL (ticks)", 20, 1, 100000, 1, 0)]
        public int NormalSlTicks { get; set; }

        [InputParameter("Normal TP (ticks)", 21, 1, 100000, 1, 0)]
        public int NormalTpTicks { get; set; }

        [InputParameter("High-volatility SL (ticks)", 22, 1, 100000, 1, 0)]
        public int WideSlTicks { get; set; }

        [InputParameter("High-volatility TP (ticks)", 23, 1, 100000, 1, 0)]
        public int WideTpTicks { get; set; }

        [InputParameter("Leg A normal offset below low (ticks)", 30, 0, 100000, 1, 0)]
        public int LegANormalOffsetTicks { get; set; }

        [InputParameter("Leg B normal offset below low (ticks)", 31, 0, 100000, 1, 0)]
        public int LegBNormalOffsetTicks { get; set; }

        [InputParameter("High-volatility offset below low (ticks)", 32, 0, 100000, 1, 0)]
        public int WideOffsetTicks { get; set; }

        [InputParameter("Maximum concurrent trades per leg", 33, 1, 10, 1, 0)]
        public int MaxConcurrentPerLeg { get; set; }

        [InputParameter("Limit expiry hours", 34, 1, 240, 1, 0)]
        public int ExpireHours { get; set; }

        [InputParameter("Signal session start hour New York", 40, 0, 23, 1, 0)]
        public int SessionStartHourNewYork { get; set; }

        [InputParameter("Signal session end hour New York", 41, 1, 24, 1, 0)]
        public int SessionEndHourNewYork { get; set; }

        [InputParameter("Trading-day boundary hour New York", 42, 0, 23, 1, 0)]
        public int TradingDayBoundaryHourNewYork { get; set; }

        [InputParameter("History days for ADR", 43, 16, 120, 1, 0)]
        public int HistoryDays { get; set; }

        [InputParameter("Minimum absolute hourly delta", 44, 0, 100000000, 1, 0)]
        public double MinimumAbsoluteDelta { get; set; }

        [InputParameter("Use tick direction if aggressor is missing", 45)]
        public bool UseTickDirectionFallback { get; set; }

        [InputParameter("Strategy order tag", 50)]
        public string StrategyTag { get; set; }

        public override string[] MonitoringConnectionsIds =>
            new[] { this.CurrentSymbol?.ConnectionId, this.CurrentAccount?.ConnectionId }
                .Where(x => !string.IsNullOrEmpty(x)).Distinct().ToArray();

        private enum SlotStatus { Free, Pending, Active, Closing }

        private sealed class HourBar
        {
            public DateTime HourNewYork;
            public double Open;
            public double High;
            public double Low;
            public double Close;
            public double Delta;
            public int Trades;
            public int ClassifiedTrades;
            public bool WasPartialAtStartup;
        }

        private sealed class DailyRange
        {
            public double High = double.MinValue;
            public double Low = double.MaxValue;
            public void Add(double high, double low)
            {
                if (high > this.High) this.High = high;
                if (low < this.Low) this.Low = low;
            }
            public bool Valid => this.High > double.MinValue && this.Low < double.MaxValue && this.High >= this.Low;
        }

        private sealed class Slot
        {
            public string Leg;
            public int Number;
            public string Tag;
            public SlotStatus Status;
            public string EntryOrderId;
            public DateTime ExpiryUtc;
            public double RequestedQuantity;
            public double OpenQuantity;
            public double EntryPrice;
            public double SlPrice;
            public double TpPrice;
        }

        private readonly object sync = new object();
        private readonly Dictionary<DateTime, DailyRange> dailyRanges = new Dictionary<DateTime, DailyRange>();
        private readonly List<Slot> slots = new List<Slot>();

        private HistoricalData minuteHistory;
        private System.Timers.Timer timer;
        private TimeZoneInfo newYorkZone;
        private HourBar currentHour;
        private string entryLimitOrderTypeId;
        private bool running;
        private bool recoveryBlocked;
        private long signals;
        private long ordersAccepted;
        private long ordersRejected;

        public CvdReversalM6EStrategy()
        {
            this.Name = "QR — CVD Reversal M6E";
            this.Description = "Divergenza prezzo/CVD 1h, long-only, due gambe dinamiche ADR14.";

            this.ArmRealOrders = false;
            this.ContractsPerTrade = 1;

            this.NormalAdrMaximumTicks = 74;
            this.DeadZoneAdrMaximumTicks = 84;
            this.AdrSessions = 14;
            this.NormalSlTicks = 30;
            this.NormalTpTicks = 10;
            this.WideSlTicks = 45;
            this.WideTpTicks = 15;
            this.LegANormalOffsetTicks = 2;
            this.LegBNormalOffsetTicks = 9;
            this.WideOffsetTicks = 44;
            this.MaxConcurrentPerLeg = 2;
            this.ExpireHours = 48;

            this.SessionStartHourNewYork = 8;
            this.SessionEndHourNewYork = 16;
            this.TradingDayBoundaryHourNewYork = 18;
            this.HistoryDays = 30;
            this.MinimumAbsoluteDelta = 0;
            this.UseTickDirectionFallback = false;
            this.StrategyTag = "CVD_REV_M6E";
        }

        protected override void OnRun()
        {
            if (!this.ResolveInputs())
                return;

            this.newYorkZone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
            this.entryLimitOrderTypeId = this.CurrentSymbol.GetAlowedOrderTypes(OrderTypeUsage.Order)
                .FirstOrDefault(x => x.Behavior == OrderTypeBehavior.Limit)?.Id;
            if (string.IsNullOrEmpty(this.entryLimitOrderTypeId))
            {
                this.Log("Nessun tipo ordine LIMIT disponibile per simbolo/connessione.", StrategyLoggingLevel.Error);
                return;
            }

            this.CreateSlots();
            this.LoadAdrHistory();
            this.CancelExistingTaggedEntryOrders();

            this.recoveryBlocked = Core.Instance.Positions.Any(p =>
                p.Symbol == this.CurrentSymbol && p.Account == this.CurrentAccount);
            if (this.recoveryBlocked)
                this.Log("Avvio con posizione M6E gia' aperta: nuovi ingressi bloccati fino a quando il simbolo torna flat.", StrategyLoggingLevel.Error);

            this.CurrentSymbol.NewLast += this.OnLast;
            Core.Instance.OrderAdded += this.OnOrderAdded;
            Core.Instance.OrderRemoved += this.OnOrderRemoved;
            Core.Instance.TradeAdded += this.OnTradeAdded;
            Core.Instance.PositionRemoved += this.OnPositionRemoved;

            this.timer = new System.Timers.Timer(1000);
            this.timer.AutoReset = true;
            this.timer.Elapsed += this.OnTimer;
            this.timer.Start();
            this.running = true;

            this.Log($"Started build=CVD-ROBUST-20261014; symbol={this.CurrentSymbol.Name}; ArmRealOrders={this.ArmRealOrders}; " +
                     $"contracts/trade={this.CalculateQuantity()}; max slots={2 * this.MaxConcurrentPerLeg}.",
                     StrategyLoggingLevel.Trading);
            this.Log("La prima ora parziale dopo l'avvio viene solo osservata e non genera segnali.", StrategyLoggingLevel.Info);
        }

        protected override void OnStop()
        {
            this.running = false;
            if (this.CurrentSymbol != null)
                this.CurrentSymbol.NewLast -= this.OnLast;
            Core.Instance.OrderAdded -= this.OnOrderAdded;
            Core.Instance.OrderRemoved -= this.OnOrderRemoved;
            Core.Instance.TradeAdded -= this.OnTradeAdded;
            Core.Instance.PositionRemoved -= this.OnPositionRemoved;

            if (this.timer != null)
            {
                this.timer.Stop();
                this.timer.Elapsed -= this.OnTimer;
                this.timer.Dispose();
                this.timer = null;
            }
            this.CancelExistingTaggedEntryOrders();
            this.minuteHistory?.Dispose();
            this.minuteHistory = null;
            base.OnStop();
        }

        private bool ResolveInputs()
        {
            if (this.CurrentSymbol != null && this.CurrentSymbol.State == BusinessObjectState.Fake)
                this.CurrentSymbol = Core.Instance.GetSymbol(this.CurrentSymbol.CreateInfo());
            if (this.CurrentAccount != null && this.CurrentAccount.State == BusinessObjectState.Fake)
                this.CurrentAccount = Core.Instance.GetAccount(this.CurrentAccount.CreateInfo());

            if (this.CurrentSymbol == null || this.CurrentAccount == null)
            {
                this.Log("Symbol o Account non specificato.", StrategyLoggingLevel.Error);
                return false;
            }
            if (this.CurrentSymbol.ConnectionId != this.CurrentAccount.ConnectionId)
            {
                this.Log("Symbol e Account devono appartenere alla stessa connessione.", StrategyLoggingLevel.Error);
                return false;
            }
            if (this.CurrentSymbol.TickSize <= 0 || this.ContractsPerTrade <= 0 ||
                this.NormalSlTicks <= 0 || this.NormalTpTicks <= 0 || this.WideSlTicks <= 0 || this.WideTpTicks <= 0 ||
                this.MaxConcurrentPerLeg < 1 || this.SessionEndHourNewYork <= this.SessionStartHourNewYork)
            {
                this.Log("Uno o piu' parametri numerici non sono validi.", StrategyLoggingLevel.Error);
                return false;
            }
            return true;
        }

        private void CreateSlots()
        {
            this.slots.Clear();
            for (int i = 1; i <= this.MaxConcurrentPerLeg; i++)
            {
                this.slots.Add(new Slot { Leg = "A", Number = i, Tag = $"{this.StrategyTag}_A{i}", Status = SlotStatus.Free });
                this.slots.Add(new Slot { Leg = "B", Number = i, Tag = $"{this.StrategyTag}_B{i}", Status = SlotStatus.Free });
            }
        }

        private void LoadAdrHistory()
        {
            DateTime from = Core.Instance.TimeUtils.DateTimeUtcNow.AddDays(-this.HistoryDays);
            this.minuteHistory = this.CurrentSymbol.GetHistory(Period.MIN1, this.CurrentSymbol.HistoryType, from);
            if (this.minuteHistory == null)
            {
                this.Log("Storico M1 non disponibile: ADR non inizializzato.", StrategyLoggingLevel.Error);
                return;
            }

            lock (this.sync)
            {
                for (int i = 0; i < this.minuteHistory.Count; i++)
                {
                    if (!(this.minuteHistory[i, SeekOriginHistory.Begin] is HistoryItemBar bar))
                        continue;
                    DateTime ny = this.ToNewYork(bar.TimeLeft);
                    DateTime key = this.GetTradingDayKey(ny);
                    if (!this.dailyRanges.TryGetValue(key, out DailyRange range))
                    {
                        range = new DailyRange();
                        this.dailyRanges[key] = range;
                    }
                    range.Add(bar.High, bar.Low);
                }
            }
            this.Log($"ADR history loaded: {this.dailyRanges.Count} trading sessions.", StrategyLoggingLevel.Info);
        }

        private void OnLast(Symbol symbol, Last last)
        {
            if (!this.running || last == null || last.Price <= 0)
                return;
            try
            {
                lock (this.sync)
                {
                    DateTime ny = this.ToNewYork(last.Time);
                    this.UpdateDailyRange(ny, last.Price);
                    this.UpdateSlotTriggers(last.Price);

                    DateTime hour = new DateTime(ny.Year, ny.Month, ny.Day, ny.Hour, 0, 0, DateTimeKind.Unspecified);
                    if (this.currentHour == null)
                    {
                        this.currentHour = this.NewHour(hour, last.Price, true);
                    }
                    else if (hour != this.currentHour.HourNewYork)
                    {
                        HourBar completed = this.currentHour;
                        this.currentHour = this.NewHour(hour, last.Price, false);
                        this.EvaluateCompletedHour(completed);
                    }
                    else
                    {
                        this.currentHour.High = Math.Max(this.currentHour.High, last.Price);
                        this.currentHour.Low = Math.Min(this.currentHour.Low, last.Price);
                        this.currentHour.Close = last.Price;
                    }

                    this.currentHour.Trades++;
                    if (last.AggressorFlag == AggressorFlag.Buy)
                    {
                        this.currentHour.Delta += last.Size;
                        this.currentHour.ClassifiedTrades++;
                    }
                    else if (last.AggressorFlag == AggressorFlag.Sell)
                    {
                        this.currentHour.Delta -= last.Size;
                        this.currentHour.ClassifiedTrades++;
                    }
                    else if (this.UseTickDirectionFallback && last.TickDirection != TickDirection.None)
                    {
                        this.currentHour.Delta += last.TickDirection == TickDirection.Up ? last.Size : -last.Size;
                        this.currentHour.ClassifiedTrades++;
                    }
                }
            }
            catch (Exception ex)
            {
                this.Log($"OnLast error: {ex.Message}", StrategyLoggingLevel.Error);
            }
        }

        private HourBar NewHour(DateTime hour, double price, bool partial) => new HourBar
        {
            HourNewYork = hour,
            Open = price,
            High = price,
            Low = price,
            Close = price,
            Delta = 0,
            WasPartialAtStartup = partial
        };

        private void EvaluateCompletedHour(HourBar bar)
        {
            if (bar.WasPartialAtStartup)
            {
                this.Log($"Hour {bar.HourNewYork:yyyy-MM-dd HH}:00 NY skipped (partial startup hour).", StrategyLoggingLevel.Info);
                return;
            }
            if (bar.HourNewYork.DayOfWeek == DayOfWeek.Saturday || bar.HourNewYork.DayOfWeek == DayOfWeek.Sunday ||
                bar.HourNewYork.Hour < this.SessionStartHourNewYork || bar.HourNewYork.Hour >= this.SessionEndHourNewYork)
                return;
            if (bar.ClassifiedTrades == 0)
            {
                this.Log($"Hour {bar.HourNewYork:yyyy-MM-dd HH}:00 NY skipped: no classified aggressor trades.", StrategyLoggingLevel.Error);
                return;
            }

            bool priceBear = bar.Close < bar.Open;
            bool cvdBull = bar.Delta > 0 && Math.Abs(bar.Delta) >= this.MinimumAbsoluteDelta;
            if (!priceBear || !cvdBull)
                return;

            double adr = this.GetAdrTicks(bar.HourNewYork);
            if (double.IsNaN(adr))
            {
                this.Log("Signal skipped: fewer than required completed ADR sessions.", StrategyLoggingLevel.Error);
                return;
            }
            this.signals++;
            if (adr > this.NormalAdrMaximumTicks && adr <= this.DeadZoneAdrMaximumTicks)
            {
                this.Log($"Signal #{this.signals} skipped in ADR dead zone: ADR{this.AdrSessions}={adr:F1} ticks.", StrategyLoggingLevel.Trading);
                return;
            }
            if (this.recoveryBlocked || Core.Instance.Positions.Any(p => p.Symbol == this.CurrentSymbol && p.Account == this.CurrentAccount &&
                    !this.slots.Any(s => s.Status == SlotStatus.Active || s.Status == SlotStatus.Closing)))
            {
                this.recoveryBlocked = true;
                this.Log("Signal blocked: an unattributed pre-existing/manual position is open on this symbol/account.", StrategyLoggingLevel.Error);
                return;
            }

            bool wide = adr > this.DeadZoneAdrMaximumTicks;
            int sl = wide ? this.WideSlTicks : this.NormalSlTicks;
            int tp = wide ? this.WideTpTicks : this.NormalTpTicks;
            int offsetA = wide ? this.WideOffsetTicks : this.LegANormalOffsetTicks;
            int offsetB = wide ? this.WideOffsetTicks : this.LegBNormalOffsetTicks;
            this.Log($"LONG signal #{this.signals}: {bar.HourNewYork:yyyy-MM-dd HH}:00 NY; O={bar.Open} C={bar.Close} " +
                     $"low={bar.Low} delta={bar.Delta:F0}; ADR={adr:F1}; regime={(wide ? "WIDE" : "NORMAL")}",
                     StrategyLoggingLevel.Trading);

            this.PlaceLeg("A", bar.Low, offsetA, sl, tp, bar.HourNewYork);
            this.PlaceLeg("B", bar.Low, offsetB, sl, tp, bar.HourNewYork);
        }

        private void PlaceLeg(string leg, double periodLow, int offsetTicks, int slTicks, int tpTicks, DateTime signalHourNy)
        {
            Slot slot = this.slots.FirstOrDefault(s => s.Leg == leg && s.Status == SlotStatus.Free);
            if (slot == null)
            {
                this.Log($"Leg {leg}: no free slot (max {this.MaxConcurrentPerLeg}).", StrategyLoggingLevel.Info);
                return;
            }

            double quantity = this.CalculateQuantity(slTicks);
            if (quantity < 1)
            {
                this.Log($"Leg {leg}: Contracts per trade is below one contract.", StrategyLoggingLevel.Error);
                return;
            }
            double tick = this.CurrentSymbol.TickSize;
            double entry = this.CurrentSymbol.RoundPriceToTickSize(periodLow - offsetTicks * tick);
            string comment = $"{slot.Tag}_{signalHourNy:yyyyMMddHH}";

            slot.Status = SlotStatus.Pending;
            slot.EntryOrderId = null;
            slot.ExpiryUtc = Core.Instance.TimeUtils.DateTimeUtcNow.AddHours(this.ExpireHours);
            slot.RequestedQuantity = quantity;
            slot.OpenQuantity = 0;
            slot.EntryPrice = entry;
            slot.SlPrice = this.CurrentSymbol.RoundPriceToTickSize(entry - slTicks * tick);
            slot.TpPrice = this.CurrentSymbol.RoundPriceToTickSize(entry + tpTicks * tick);

            this.Log($"Leg {leg}/{slot.Number}: BUY LIMIT={entry}, SL={slTicks} ticks, TP={tpTicks} ticks, qty={quantity}, expires={slot.ExpiryUtc:u}.",
                     StrategyLoggingLevel.Trading);
            if (!this.ArmRealOrders)
            {
                this.Log($"Leg {leg}/{slot.Number}: ARM REAL ORDERS=false, order simulated only in log.", StrategyLoggingLevel.Trading);
                this.ResetSlot(slot);
                return;
            }

            TradingOperationResult result = Core.Instance.PlaceOrder(new PlaceOrderRequestParameters
            {
                Symbol = this.CurrentSymbol,
                Account = this.CurrentAccount,
                Side = Side.Buy,
                OrderTypeId = this.entryLimitOrderTypeId,
                Price = entry,
                Quantity = quantity,
                TimeInForce = TimeInForce.GTC,
                Comment = comment,
                StopLoss = SlTpHolder.CreateSL(slTicks, PriceMeasurement.Offset, false, quantity),
                TakeProfit = SlTpHolder.CreateTP(tpTicks, PriceMeasurement.Offset, quantity)
            });

            if (result.Status == TradingOperationResultStatus.Failure)
            {
                this.ordersRejected++;
                this.Log($"Leg {leg}/{slot.Number}: entry refused: {result.Message}", StrategyLoggingLevel.Error);
                this.ResetSlot(slot);
            }
            else
            {
                slot.EntryOrderId = result.OrderId;
                this.ordersAccepted++;
            }
        }

        private double CalculateQuantity(int slTicks = 30)
        {
            if (this.UseRiskSizing)
                return Math.Floor((this.SetupRiskUsd / 2) / (slTicks * 1.25 + this.RoundTripCostUsd));
            int raw = Math.Max(1, this.ContractsPerTrade);
            if (this.CurrentSymbol != null)
            {
                if (this.CurrentSymbol.MinLot > 0) raw = Math.Max(raw, (int)Math.Ceiling(this.CurrentSymbol.MinLot));
                if (this.CurrentSymbol.MaxLot > 0) raw = Math.Min(raw, (int)Math.Floor(this.CurrentSymbol.MaxLot));
            }
            return raw;
        }

        private void OnOrderAdded(Order order)
        {
            if (!this.IsOurOrder(order)) return;
            lock (this.sync)
            {
                Slot slot = this.FindSlot(order);
                if (slot != null && slot.Status == SlotStatus.Pending)
                    slot.EntryOrderId = order.Id;
            }
        }

        private void OnOrderRemoved(Order order)
        {
            if (!this.IsOurOrder(order)) return;
            lock (this.sync)
            {
                Slot slot = this.FindSlot(order);
                if (slot == null) return;
                if (order.Status == OrderStatus.Filled || order.FilledQuantity > 0)
                {
                    slot.Status = SlotStatus.Active;
                    slot.OpenQuantity = order.FilledQuantity > 0 ? order.FilledQuantity : slot.RequestedQuantity;
                    if (order.AverageFillPrice > 0)
                    {
                        double riskDistance = Math.Abs(slot.EntryPrice - slot.SlPrice);
                        double rewardDistance = Math.Abs(slot.TpPrice - slot.EntryPrice);
                        slot.EntryPrice = order.AverageFillPrice;
                        slot.SlPrice = this.CurrentSymbol.RoundPriceToTickSize(slot.EntryPrice - riskDistance);
                        slot.TpPrice = this.CurrentSymbol.RoundPriceToTickSize(slot.EntryPrice + rewardDistance);
                    }
                    this.Log($"{slot.Tag}: entry filled qty={slot.OpenQuantity} avg={slot.EntryPrice}.", StrategyLoggingLevel.Trading);
                }
                else if (slot.Status == SlotStatus.Pending)
                {
                    this.Log($"{slot.Tag}: pending entry removed, status={order.Status}.", StrategyLoggingLevel.Info);
                    this.ResetSlot(slot);
                }
            }
        }

        private void OnTradeAdded(Trade trade)
        {
            if (trade == null || trade.Symbol != this.CurrentSymbol || trade.Account != this.CurrentAccount)
                return;
            lock (this.sync)
            {
                Slot entrySlot = this.slots.FirstOrDefault(s => s.Status == SlotStatus.Pending &&
                    ((!string.IsNullOrEmpty(s.EntryOrderId) && s.EntryOrderId == trade.OrderId) ||
                     (!string.IsNullOrEmpty(trade.Comment) && trade.Comment.StartsWith(s.Tag, StringComparison.Ordinal))));
                if (entrySlot != null && trade.Side == Side.Buy)
                {
                    double oldQty = entrySlot.OpenQuantity;
                    entrySlot.OpenQuantity += trade.Quantity;
                    entrySlot.EntryPrice = oldQty <= 0 ? trade.Price :
                        ((entrySlot.EntryPrice * oldQty) + trade.Price * trade.Quantity) / entrySlot.OpenQuantity;
                    entrySlot.Status = SlotStatus.Active;
                    return;
                }

                if (trade.Side == Side.Sell)
                {
                    double remaining = trade.Quantity;
                    foreach (Slot slot in this.slots.Where(s => s.Status == SlotStatus.Closing)
                                                        .OrderBy(s => s.Leg).ThenBy(s => s.Number).ToList())
                    {
                        double used = Math.Min(remaining, slot.OpenQuantity > 0 ? slot.OpenQuantity : slot.RequestedQuantity);
                        slot.OpenQuantity -= used;
                        remaining -= used;
                        if (slot.OpenQuantity <= 0.0000001)
                            this.ResetSlot(slot);
                        if (remaining <= 0.0000001) break;
                    }
                }
            }
        }

        private void OnPositionRemoved(Position position)
        {
            if (position == null || position.Symbol != this.CurrentSymbol || position.Account != this.CurrentAccount)
                return;
            lock (this.sync)
            {
                if (!Core.Instance.Positions.Any(p => p.Symbol == this.CurrentSymbol && p.Account == this.CurrentAccount))
                {
                    foreach (Slot slot in this.slots.Where(s => s.Status == SlotStatus.Active || s.Status == SlotStatus.Closing).ToList())
                        this.ResetSlot(slot);
                    this.recoveryBlocked = false;
                    this.Log("M6E position flat: active slots released.", StrategyLoggingLevel.Trading);
                }
            }
        }

        private void UpdateSlotTriggers(double lastPrice)
        {
            foreach (Slot slot in this.slots.Where(s => s.Status == SlotStatus.Active))
            {
                if (lastPrice <= slot.SlPrice || lastPrice >= slot.TpPrice)
                {
                    slot.Status = SlotStatus.Closing;
                    this.Log($"{slot.Tag}: bracket boundary reached at {lastPrice}; awaiting exit fill.", StrategyLoggingLevel.Trading);
                }
            }
        }

        private void OnTimer(object sender, ElapsedEventArgs e)
        {
            if (!this.running || !this.ArmRealOrders) return;
            try
            {
                lock (this.sync)
                {
                    DateTime now = Core.Instance.TimeUtils.DateTimeUtcNow;
                    foreach (Slot slot in this.slots.Where(s => s.Status == SlotStatus.Pending && now >= s.ExpiryUtc).ToList())
                    {
                        Order order = Core.Instance.Orders.FirstOrDefault(o => o.Symbol == this.CurrentSymbol && o.Account == this.CurrentAccount &&
                            ((!string.IsNullOrEmpty(slot.EntryOrderId) && o.Id == slot.EntryOrderId) ||
                             (!string.IsNullOrEmpty(o.Comment) && o.Comment.StartsWith(slot.Tag, StringComparison.Ordinal))));
                        if (order == null)
                        {
                            this.ResetSlot(slot);
                            continue;
                        }
                        TradingOperationResult result = order.Cancel();
                        if (result.Status == TradingOperationResultStatus.Failure)
                            this.Log($"{slot.Tag}: 48h expiry cancellation failed: {result.Message}", StrategyLoggingLevel.Error);
                        else
                            this.Log($"{slot.Tag}: 48h pending limit cancelled.", StrategyLoggingLevel.Trading);
                    }
                }
            }
            catch (Exception ex)
            {
                this.Log($"Expiry timer error: {ex.Message}", StrategyLoggingLevel.Error);
            }
        }

        private bool IsOurOrder(Order order) => order != null && order.Symbol == this.CurrentSymbol &&
            order.Account == this.CurrentAccount && !string.IsNullOrEmpty(order.Comment) &&
            order.Comment.StartsWith(this.StrategyTag, StringComparison.Ordinal);

        private Slot FindSlot(Order order) => this.slots.FirstOrDefault(s =>
            (!string.IsNullOrEmpty(s.EntryOrderId) && s.EntryOrderId == order.Id) ||
            (!string.IsNullOrEmpty(order.Comment) && order.Comment.StartsWith(s.Tag, StringComparison.Ordinal)));

        private void CancelExistingTaggedEntryOrders()
        {
            if (!this.ArmRealOrders || this.CurrentSymbol == null || this.CurrentAccount == null || string.IsNullOrEmpty(this.StrategyTag))
                return;
            foreach (Order order in Core.Instance.Orders.Where(o => o.Symbol == this.CurrentSymbol && o.Account == this.CurrentAccount &&
                         string.IsNullOrEmpty(o.PositionId) && !string.IsNullOrEmpty(o.Comment) &&
                         o.Comment.StartsWith(this.StrategyTag, StringComparison.Ordinal)).ToList())
            {
                TradingOperationResult result = order.Cancel();
                if (result.Status == TradingOperationResultStatus.Failure)
                    this.Log($"Could not cancel stale entry {order.Id}: {result.Message}", StrategyLoggingLevel.Error);
            }
        }

        private void ResetSlot(Slot slot)
        {
            slot.Status = SlotStatus.Free;
            slot.EntryOrderId = null;
            slot.ExpiryUtc = default;
            slot.RequestedQuantity = 0;
            slot.OpenQuantity = 0;
            slot.EntryPrice = 0;
            slot.SlPrice = 0;
            slot.TpPrice = 0;
        }

        private void UpdateDailyRange(DateTime ny, double price)
        {
            DateTime key = this.GetTradingDayKey(ny);
            if (!this.dailyRanges.TryGetValue(key, out DailyRange range))
            {
                range = new DailyRange();
                this.dailyRanges[key] = range;
            }
            range.Add(price, price);
        }

        private double GetAdrTicks(DateTime signalNy)
        {
            DateTime signalDay = this.GetTradingDayKey(signalNy);
            List<DailyRange> prior = this.dailyRanges.Where(kv => kv.Key < signalDay && kv.Value.Valid)
                .OrderByDescending(kv => kv.Key).Take(this.AdrSessions).Select(kv => kv.Value).ToList();
            if (prior.Count < this.AdrSessions) return double.NaN;
            return prior.Average(x => (x.High - x.Low) / this.CurrentSymbol.TickSize);
        }

        private DateTime GetTradingDayKey(DateTime ny) =>
            ny.Hour >= this.TradingDayBoundaryHourNewYork ? ny.Date.AddDays(1) : ny.Date;

        private DateTime ToNewYork(DateTime time)
        {
            DateTime utc = time.Kind == DateTimeKind.Utc ? time : DateTime.SpecifyKind(time, DateTimeKind.Utc);
            return TimeZoneInfo.ConvertTimeFromUtc(utc, this.newYorkZone);
        }
    }
}
