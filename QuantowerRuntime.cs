using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Globalization;
using System.Text.Json;
using System.Net.Http;
using System.Threading;
using TradingPlatform.BusinessLayer;

namespace QuantResearch.Autonomous
{
    public abstract class AutonomousMnq : Strategy, ICurrentSymbol, ICurrentAccount
    {
        [InputParameter("MNQ contract symbol",0)] public Symbol CurrentSymbol {get;set;}
        [InputParameter("Demo account",1)] public Account CurrentAccount {get;set;}
        [InputParameter("Enable orders on selected demo account",2)] public bool EnableOrders {get;set;}
        [InputParameter("Contracts",3,1,100,1,0)] public int Contracts {get;set;}=1;
        [InputParameter("Use risk sizing",4)] public bool UseRiskSizing {get;set;}
        [InputParameter("Max risk per setup USD",5,1,50000,1,0)] public double RiskBudgetUsd {get;set;}=500;
        [InputParameter("RT costs USD per contract for sizing",6,0,100,0.1,2)] public double RoundTripCostUsd {get;set;}=1;
        [InputParameter("Maximum contracts when risk sizing",7,1,100,1,0)] public int MaxContracts {get;set;}=100;
        [InputParameter("M1 history lookback days",8,25,180,1,0)] public int HistoryDays {get;set;}=60;
        [InputParameter("Frozen model JSON",9)] public string AssetsPath {get;set;}= @"C:\Quantower\Settings\Scripts\ScriptsData\QuantResearchAutonomous\frozen_models.json";
        [InputParameter("Persistent state folder",10)] public string StateFolder {get;set;}= @"C:\Quantower\Settings\Scripts\ScriptsData\QuantResearchAutonomous\state";
        [InputParameter("VXN daily cache JSON",11)] public string VxnDailyPath {get;set;}= @"C:\Quantower\Settings\Scripts\ScriptsData\QuantResearchAutonomous\vxn_daily.json";

        public override string[] MonitoringConnectionsIds=>new[]{CurrentSymbol?.ConnectionId,CurrentAccount?.ConnectionId}.Where(x=>!string.IsNullOrEmpty(x)).Distinct().ToArray();
        protected abstract ModelKind Kind {get;}
        private readonly object gate=new();
        private static readonly object entryGate=new();
        private static readonly Dictionary<string,string> reservations=new();
        private string gateKey,tag,stateFile,marketType;
        private SignalEngine engine;
        private System.Threading.Timer timer;
        private readonly List<(DateTime Time,double Price,double Volume)> buffered=new();
        private bool warming,running,pending,blocked;
        private DateTime pendingTime,deadline=DateTime.MaxValue,lastSave,lastTick,lastVxnDownload;
        private DateTime vxnForDate,nextVxnRetry,nextCacheCheck;
        private bool vxnReady;
        private string positionId;
        private HistoricalData minutes,ticks;
        private static readonly HttpClient http=new(){Timeout=TimeSpan.FromSeconds(15)};

        protected override void OnRun()
        {
            try
            {
                if(CurrentSymbol?.State==BusinessObjectState.Fake)CurrentSymbol=Core.Instance.GetSymbol(CurrentSymbol.CreateInfo());
                if(CurrentAccount?.State==BusinessObjectState.Fake)CurrentAccount=Core.Instance.GetAccount(CurrentAccount.CreateInfo());
                if(CurrentSymbol==null||CurrentAccount==null||CurrentSymbol.ConnectionId!=CurrentAccount.ConnectionId)throw new InvalidOperationException("Select symbol and demo account on the same connection.");
                // Contract identity matters: a CFD or NQ has a different tick
                // value. This runtime and risk sizing implement MNQ only.
                if(!CurrentSymbol.Name.ToUpperInvariant().Contains("MNQ")||Math.Abs(CurrentSymbol.TickSize-.25)>1e-9)throw new InvalidOperationException("Select an MNQ futures contract with tick size 0.25.");
                if(Contracts<1||RiskBudgetUsd<=0||MaxContracts<1)throw new InvalidOperationException("Invalid size parameters.");
                marketType=CurrentSymbol.GetAlowedOrderTypes(OrderTypeUsage.Order).FirstOrDefault(x=>x.Behavior==OrderTypeBehavior.Market)?.Id;
                if(string.IsNullOrEmpty(marketType))throw new InvalidOperationException("Connection does not support market entry.");
                var assets=FrozenAssets.Read(AssetsPath);
                if(assets.Coef.Length!=29||assets.Multipliers.Length!=60)throw new InvalidOperationException("Invalid frozen model asset.");
                Directory.CreateDirectory(StateFolder);
                tag=$"QR_{Kind}_{CurrentAccount.Id}_{CurrentSymbol.Id}";
                string safe=string.Concat(tag.Select(c=>Path.GetInvalidFileNameChars().Contains(c)?'_':c));
                stateFile=Path.Combine(StateFolder,safe+(EnableOrders?"_orders":"_dryrun")+".json");
                LearningState state=File.Exists(stateFile)?JsonSerializer.Deserialize<LearningState>(File.ReadAllText(stateFile)):new()
                {Impulse=assets.ImpulseSeed,Vxn=assets.VxnSeed,Atr=assets.AtrSeed};
                engine=new(Kind,assets,state){Submit=Submit,Log=s=>Log(s,StrategyLoggingLevel.Info)};
                gateKey=CurrentAccount.ConnectionId+"/"+CurrentAccount.Id+"/"+CurrentSymbol.Id;
                warming=running=true;
                CurrentSymbol.NewLast+=OnLast;
                Core.Instance.PositionAdded+=OnPositionAdded;
                Core.Instance.PositionRemoved+=OnPositionRemoved;
                if(Kind==ModelKind.Vxn)RefreshVxn();
                DateTime now=Core.Instance.TimeUtils.DateTimeUtcNow;
                DateTime start=engine.LocalUtc(engine.ToCentral(now).Date,false);
                minutes=CurrentSymbol.GetHistory(Period.MIN1,HistoryType.Last,now.AddDays(-HistoryDays),start);
                if(minutes==null||minutes.Count<5000)throw new InvalidOperationException("Insufficient M1 history for ATR/ADX/overnight bootstrap.");
                for(int i=0;i<minutes.Count;i++)
                {
                    if(minutes[i,SeekOriginHistory.Begin] is HistoryItemBar b&&b.TimeLeft<start)
                        engine.WarmMinute(new(){Time=Utc(b.TimeLeft),Open=b.Open,High=b.High,Low=b.Low,Close=b.Close,Volume=b.Volume});
                }
                // Exact current-session tick warmup preserves range40 segment
                // boundaries and tick-volume VWAP when starting mid-session.
                ticks=CurrentSymbol.GetHistory(Period.TICK1,HistoryType.Last,start,now);
                DateTime first=DateTime.MaxValue;
                if(ticks!=null)
                {
                    for(int i=0;i<ticks.Count;i++)if(ticks[i,SeekOriginHistory.Begin] is HistoryItemLast b)
                    {
                        var time=Utc(b.TimeLeft);if(time<first)first=time;
                        if(b.Volume>0&&time<=now)engine.Tick(time,b.Price,b.Volume);
                    }
                }
                if(first>start.AddMinutes(2)&&engine.ToCentral(now).TimeOfDay>TimeSpan.FromMinutes(2))
                    throw new InvalidOperationException("Current-day tick history is incomplete. Exact startup cannot be reconstructed; start before the next session or obtain tick history.");
                engine.TickWarmupComplete=true;
                lock(gate)
                {
                    // Historical request is bounded at 'now'. Buffered prints
                    // at or before that snapshot already occur in tick history.
                    foreach(var t in buffered.Where(x=>x.Time>now).OrderBy(x=>x.Time))engine.Tick(t.Time,t.Price,t.Volume);
                    buffered.Clear();warming=false;engine.DecisionsEnabled=true;
                }
                minutes.Dispose();minutes=null;ticks?.Dispose();ticks=null;
                // No blind adoption of pre-existing net positions after restart.
                blocked=Core.Instance.Positions.Any(p=>p.Account==CurrentAccount&&p.Symbol==CurrentSymbol);
                if(blocked)Log("Existing MNQ position: entries blocked until symbol/account is flat. Attached broker brackets remain in place.",StrategyLoggingLevel.Error);
                timer=new System.Threading.Timer(OnTimer,null,500,500);
                Save();
                Log($"READY {Kind}; runtime=QR_NATIVE_20261014_FIRST_SIGNAL; autonomous; orders={EnableOrders}; size={Contracts}; model={assets.Build}. Charts are not needed for signal generation.",StrategyLoggingLevel.Trading);
            }
            catch(Exception ex)
            {
                Log("Startup failed: "+ex.Message,StrategyLoggingLevel.Error);
                Cleanup();
            }
        }
        private static DateTime Utc(DateTime t)=>t.Kind==DateTimeKind.Local?t.ToUniversalTime():DateTime.SpecifyKind(t,DateTimeKind.Utc);
        private void OnLast(Symbol s,Last last)
        {
            if(last==null||last.Price<=0||last.Size<=0)return;
            lock(gate)
            {
                if(!running)return;
                var stamp=Utc(last.Time);
                lastTick=stamp;
                if(warming){buffered.Add((stamp,last.Price,last.Size));return;}
                try{engine.Tick(stamp,last.Price,last.Size);}catch(Exception ex){blocked=true;Log("Engine blocked: "+ex.Message,StrategyLoggingLevel.Error);}
            }
        }
        private bool Submit(OrderIntent intent)
        {
            if(Kind==ModelKind.Vxn&&(!vxnReady||vxnForDate!=engine.ToRome(Core.Instance.TimeUtils.DateTimeUtcNow).Date))return false;
            int tpTicks=(int)Math.Ceiling(intent.Tp/CurrentSymbol.TickSize-1e-10);
            int slTicks=(int)Math.Ceiling(intent.Sl/CurrentSymbol.TickSize-1e-10);
            double perContract=slTicks*.50+RoundTripCostUsd;
            int quantity=UseRiskSizing?Math.Min(MaxContracts,(int)Math.Floor(RiskBudgetUsd/perContract)):Contracts;
            if(quantity<1||perContract*quantity>RiskBudgetUsd){Log($"SKIP risk cap: perContract={perContract:F2}; qty={quantity}",StrategyLoggingLevel.Info);return false;}
            if(!EnableOrders)
            {
                Log($"DRY RUN {Kind} {(intent.Direction>0?"BUY":"SELL")} qty={quantity}; TP={tpTicks} ticks SL={slTicks} ticks; {intent.Detail}",StrategyLoggingLevel.Trading);
                return true;
            }
            lock(entryGate)
            {
                if(blocked||pending||reservations.ContainsKey(gateKey)||Core.Instance.Positions.Any(p=>p.Account==CurrentAccount&&p.Symbol==CurrentSymbol)||
                    Core.Instance.Orders.Any(o=>o.Account==CurrentAccount&&o.Symbol==CurrentSymbol))return false;
                if(Core.Instance.TimeUtils.DateTimeUtcNow-lastTick>TimeSpan.FromSeconds(5))return false;
                reservations[gateKey]=tag;pending=true;pendingTime=Core.Instance.TimeUtils.DateTimeUtcNow;deadline=intent.Deadline;
                var request=new PlaceOrderRequestParameters
                {
                    Symbol=CurrentSymbol,Account=CurrentAccount,OrderTypeId=marketType,Quantity=quantity,
                    Side=intent.Direction>0?Side.Buy:Side.Sell,TimeInForce=TimeInForce.Day,
                    Comment=tag+"_"+intent.Time.Ticks,
                    StopLoss=SlTpHolder.CreateSL(slTicks,PriceMeasurement.Offset,false,quantity),
                    TakeProfit=SlTpHolder.CreateTP(tpTicks,PriceMeasurement.Offset,quantity)
                };
                var result=Core.Instance.PlaceOrder(request);
                if(result.Status==TradingOperationResultStatus.Failure){pending=false;reservations.Remove(gateKey);Log("Entry rejected: "+result.Message,StrategyLoggingLevel.Error);return false;}
                Log($"SUBMITTED {Kind}; qty={quantity}; TP={tpTicks} ticks SL={slTicks} ticks; {intent.Detail}",StrategyLoggingLevel.Trading);
                return true;
            }
        }
        private void OnPositionAdded(Position p)
        {
            if(p.Symbol!=CurrentSymbol||p.Account!=CurrentAccount)return;
            lock(gate)
            {
                if(!pending)return;
                positionId=p.Id;pending=false;
                Log($"FILLED {Kind}; price={p.OpenPrice}; qty={p.Quantity}; position={p.Id}",StrategyLoggingLevel.Trading);
                Save();
            }
        }
        private void OnPositionRemoved(Position p)
        {
            if(p.Symbol!=CurrentSymbol||p.Account!=CurrentAccount)return;
            lock(gate)
            {
                if(p.Id==positionId){positionId=null;deadline=DateTime.MaxValue;Release();CancelTaggedOrders(p.Id);}
                if(!Core.Instance.Positions.Any(x=>x.Symbol==CurrentSymbol&&x.Account==CurrentAccount))blocked=false;
                Save();
            }
        }
        private void OnTimer(object state)
        {
            lock(gate)
            {
                if(!running||warming)return;
                try
                {
                    DateTime now=Core.Instance.TimeUtils.DateTimeUtcNow;
                    engine.Advance(now);
                    if(EnableOrders&&positionId!=null&&now>=deadline)
                    {
                        var pos=Core.Instance.Positions.FirstOrDefault(p=>p.Id==positionId&&p.Account==CurrentAccount&&p.Symbol==CurrentSymbol);
                        if(pos!=null){var result=pos.Close();Log("Time exit: "+result.Message,StrategyLoggingLevel.Trading);}
                    }
                    if(pending&&now-pendingTime>TimeSpan.FromSeconds(30))
                    {
                        // Unknown order outcome is a block, never a retry.
                        blocked=true;Log("Pending entry over 30s. Inspect broker orders; automatic retries are disabled.",StrategyLoggingLevel.Error);
                    }
                    if(now-lastSave>TimeSpan.FromMinutes(1))Save();
                    if(Kind==ModelKind.Vxn&&now>=nextCacheCheck)
                    {
                        nextCacheCheck=now.AddMinutes(1);
                        if(vxnForDate!=engine.ToRome(now).Date)vxnReady=false;
                        ReadVxnCache();
                        if(!vxnReady&&now>=nextVxnRetry)RefreshVxn();
                    }
                }
                catch(Exception ex){blocked=true;Log("Timer blocked: "+ex.Message,StrategyLoggingLevel.Error);}
            }
        }
        private void ReadVxnCache()
        {
            var today=engine.ToRome(Core.Instance.TimeUtils.DateTimeUtcNow).Date;
            try
            {
                var snapshot=DailyVxnSnapshot.Read(VxnDailyPath,today);
                if(snapshot==null)return;
                bool changed=!vxnReady||engine.PreviousVxnClose!=snapshot.Close;
                engine.PreviousVxnClose=snapshot.Close;vxnForDate=today;vxnReady=true;
                if(changed)Log($"VXN daily cache: closeDate={snapshot.CloseDate}; value={snapshot.Close:F2}; for={snapshot.ForDate}",StrategyLoggingLevel.Info);
            }
            catch(Exception ex){Log("VXN cache unreadable: "+ex.Message,StrategyLoggingLevel.Info);}
        }
        private void RefreshVxn()
        {
            ReadVxnCache();
            if(vxnReady)return;
            nextVxnRetry=Core.Instance.TimeUtils.DateTimeUtcNow.AddMinutes(15);
            try{DownloadVxn();}
            catch(Exception ex)
            {
                vxnReady=false;engine.PreviousVxnClose=0;
                Log("VXN entry paused: "+ex.Message+"; retry in 15 minutes or after daily cache update.",StrategyLoggingLevel.Error);
            }
        }
        private void DownloadVxn()
        {
            DateTime now=Core.Instance.TimeUtils.DateTimeUtcNow;
            lastVxnDownload=now;
            string csv=http.GetStringAsync("https://cdn.cboe.com/api/global/us_indices/daily_prices/VXN_History.csv").GetAwaiter().GetResult();
            DateTime today=engine.ToRome(now).Date,last=DateTime.MinValue;
            double close=0;
            foreach(string line in csv.Split('\n'))
            {
                var c=line.Trim().Split(',');if(c.Length<5)continue;
                if(DateTime.TryParseExact(c[0].Trim('"'),"MM/dd/yyyy",CultureInfo.InvariantCulture,DateTimeStyles.None,out var day)&&day<today&&day>last&&
                    double.TryParse(c[4].Trim('"'),NumberStyles.Any,CultureInfo.InvariantCulture,out var value)) {last=day;close=value;}
            }
            if(close<=0||today-last>TimeSpan.FromDays(5))throw new InvalidOperationException("Cboe VXN previous close missing/stale.");
            new DailyVxnSnapshot{ForDate=today.ToString("yyyy-MM-dd"),CloseDate=last.ToString("yyyy-MM-dd"),Close=close,UpdatedUtc=now,
                Source="https://cdn.cboe.com/api/global/us_indices/daily_prices/VXN_History.csv"}.Write(VxnDailyPath);
            engine.PreviousVxnClose=close;
            vxnForDate=today;vxnReady=true;
            Log($"VXN previous completed date={last:yyyy-MM-dd}; close={close:F2}",StrategyLoggingLevel.Info);
        }
        private void Save()
        {
            if(engine==null||stateFile==null)return;
            string temp=stateFile+".tmp";
            File.WriteAllText(temp,JsonSerializer.Serialize(engine.State));File.Move(temp,stateFile,true);
            lastSave=Core.Instance.TimeUtils.DateTimeUtcNow;
        }
        private void Release(){lock(entryGate){if(gateKey!=null&&reservations.TryGetValue(gateKey,out var owner)&&owner==tag)reservations.Remove(gateKey);}}
        private void CancelTaggedOrders(string closedPosition=null)
        {
            if(!EnableOrders||CurrentSymbol==null||CurrentAccount==null)return;
            foreach(var o in Core.Instance.Orders.Where(o=>o.Account==CurrentAccount&&o.Symbol==CurrentSymbol&&
                ((closedPosition!=null&&o.PositionId==closedPosition)||(o.Comment?.StartsWith(tag+"_",StringComparison.Ordinal)==true&&string.IsNullOrEmpty(o.PositionId)))).ToArray())o.Cancel();
        }
        protected override void OnStop(){Save();Cleanup();base.OnStop();}
        private void Cleanup()
        {
            running=false;timer?.Dispose();timer=null;
            if(CurrentSymbol!=null)CurrentSymbol.NewLast-=OnLast;
            Core.Instance.PositionAdded-=OnPositionAdded;Core.Instance.PositionRemoved-=OnPositionRemoved;
            minutes?.Dispose();ticks?.Dispose();minutes=ticks=null;
            // Existing positions keep attached brackets; stop does not flatten.
            CancelTaggedOrders();if(positionId==null)Release();
        }
    }
    public sealed class ImpulseAdaptiveMnq : AutonomousMnq
    {
        protected override ModelKind Kind=>ModelKind.Impulse;
        public ImpulseAdaptiveMnq(){Name="QR — Impulso MNQ adattiva WF";Description="Range40 body>=75%, session ADX30-35/range239-407; causal 90-day exit selection.";}
    }
    public sealed class VxnReversalMnq : AutonomousMnq
    {
        protected override ModelKind Kind=>ModelKind.Vxn;
        public VxnReversalMnq(){Name="QR — VXN Reversal 5m WF";Description="Frozen 2024 logistic model; P(contraction)>=70%; first upper touch; wait60 + deceleration; quarterly WF exits.";}
    }
    public sealed class VaultBreakMnq : AutonomousMnq
    {
        protected override ModelKind Kind=>ModelKind.Vault;
        public VaultBreakMnq(){Name="QR — Vault Break MNQ";Description="30m long above midnight CT VWAP/noise; TP40 SL75; max3; exit14:30 CT.";}
    }
    public sealed class OvernightOrbMnq : AutonomousMnq
    {
        protected override ModelKind Kind=>ModelKind.Overnight;
        public OvernightOrbMnq(){Name="QR — Overnight Bias ORB MNQ";Description="23:00-08:30 CT bias; OR15; ADX15>20; SL30% prior ATR15, TP3x; exit14:30 CT.";}
    }
}
