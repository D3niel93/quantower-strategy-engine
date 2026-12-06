using System;
using System.Collections.Generic;
using System.Linq;

namespace QuantResearch.Autonomous
{
    public enum ModelKind { Impulse, Vxn, Vault, Overnight }
    public sealed class OrderIntent
    {
        public DateTime Time {get;set;}
        public int Direction {get;set;}
        public double Price {get;set;}
        public double Tp {get;set;}
        public double Sl {get;set;}
        public DateTime Deadline {get;set;}=DateTime.MaxValue;
        public string Detail {get;set;}
    }
    public sealed class SignalEngine
    {
        private readonly ModelKind kind;
        private readonly FrozenAssets assets;
        public readonly LearningState State;
        public Func<OrderIntent,bool> Submit;
        public Action<string> Log;
        public double PreviousVxnClose;
        public bool TickWarmupComplete;
        public bool DecisionsEnabled;
        private readonly TimeZoneInfo rome=TimeZoneInfo.FindSystemTimeZoneById("W. Europe Standard Time");
        private readonly TimeZoneInfo central=TimeZoneInfo.FindSystemTimeZoneById("Central Standard Time");
        private Candle minute, bucket;
        private readonly List<Candle> dayMinutes=new();
        private DateTime ctDay, romeDay, onDay;
        private readonly Queue<double> dailyTrueRanges=new();
        private double sessionOpen, previousDailyClose=double.NaN, pv, vv;
        private Candle daily;
        private Wilder impulseIndicators=new(), adx15=new();
        private double sessionHigh=double.MinValue, sessionLow=double.MaxValue;
        private double impulseOpen, impulseHigh, impulseLow;
        private bool impulseStarted;
        private int dailyTrades, cashSide;
        private double onHigh=double.MinValue,onLow=double.MaxValue,orHigh=double.MinValue,orLow=double.MaxValue;
        private int onMinutes,orMinutes;
        private double cashOpen;
        private readonly VxnFeatures vxnFeatures;
        private DateTime bandStart,bandEnd;
        private double upper,lower;
        private bool consumed, eligible;
        private bool vxnSessionValid=true;
        private readonly List<(DateTime Time,double Price)> confirmations=new();
        private readonly LinkedList<(DateTime Time,double Price)> ticks60=new();
        private double lastPrice;
        private DateTime lastTick;
        private DateTime incomingTime;
        private double incomingPrice;
        private (int Tp,int Sl) vxnPair;
        private DateTime selectionQuarter;
        public SignalEngine(ModelKind kind,FrozenAssets assets,LearningState state)
        {
            this.kind=kind;this.assets=assets;State=state;vxnFeatures=new(assets);
            // JSON restores lists independently; reconnect pending candidate
            // outcomes so their completions update the learner after restart.
            foreach(var g in State.Ghosts)
            {
                var setup=(g.Regime=="VXN"?State.Vxn:State.Impulse).FirstOrDefault(x=>x.Time==g.Time);
                if(setup!=null)setup.Outcomes=g.Outcomes;
            }
        }
        public DateTime ToRome(DateTime t)=>TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(t,DateTimeKind.Utc),rome);
        public DateTime ToCentral(DateTime t)=>TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(t,DateTimeKind.Utc),central);
        public DateTime LocalUtc(DateTime t,bool isRome)=>TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(t,DateTimeKind.Unspecified),isRome?rome:central);
        private static DateTime Floor(DateTime t,int minutes)=>new(t.Year,t.Month,t.Day,t.Hour,t.Minute/minutes*minutes,0,DateTimeKind.Utc);
        public void WarmMinute(Candle b)
        {
            if(b.Time.Kind==DateTimeKind.Local)b.Time=b.Time.ToUniversalTime();
            else b.Time=DateTime.SpecifyKind(b.Time,DateTimeKind.Utc);
            AddMinute(b); // Quotes bootstrap today's exact VWAP separately.
        }
        public void Tick(DateTime t,double p,double volume)
        {
            if(t<lastTick)return;
            incomingTime=t;incomingPrice=p;
            // Resolve confirmations at a timer boundary using the LAST already
            // observed quote, before accepting a quote with a later timestamp.
            Advance(t);
            foreach(var g in State.Ghosts)if(t>g.Time)g.Tick(t,p,kind==ModelKind.Vxn);
            State.Ghosts.RemoveAll(g=>g.AllClosed);
            DateTime slot=Floor(t,1);
            if(minute!=null&&slot!=minute.Time)
            {
                AddMinute(minute);
                minute=null;
            }
            var ct=ToCentral(t);
            EnsureCtDay(ct.Date);
            if(ct.Hour<16){pv+=p*volume;vv+=volume;}
            if(minute==null)minute=new(){Time=slot,Open=p,High=p,Low=p,Close=p,Volume=volume,Vwap=vv>0?pv/vv:double.NaN};
            else{minute.High=Math.Max(minute.High,p);minute.Low=Math.Min(minute.Low,p);minute.Close=p;minute.Volume+=volume;minute.Vwap=vv>0?pv/vv:double.NaN;}
            lastPrice=p;lastTick=t;
            if(kind==ModelKind.Vxn)
            {
                ticks60.AddLast((t,p));
                while(ticks60.First!=null&&ticks60.First.Value.Time<t.AddSeconds(-65))ticks60.RemoveFirst();
            }
            if(kind==ModelKind.Impulse)ImpulseTick(t,p);
            if(kind==ModelKind.Vxn&&t>=bandStart&&t<bandEnd&&eligible&&!consumed)
            {
                // Original event ledger chooses the first touch of either band.
                if(p<=lower){consumed=true;}
                else if(p>=upper){consumed=true;confirmations.Add((t,p));}
            }
        }
        public void Advance(DateTime now)
        {
            if(kind!=ModelKind.Vxn)return;
            foreach(var c in confirmations.Where(x=>now>=x.Time.AddSeconds(60)).ToArray())
            {
                confirmations.Remove(c);
                if(lastTick>c.Time.AddSeconds(60)||lastTick<c.Time.AddSeconds(55))continue;
                var mid=ticks60.LastOrDefault(x=>x.Time<=c.Time.AddSeconds(30));
                if(mid.Time==default)continue;
                bool decel=lastPrice-mid.Price<mid.Price-c.Price;
                if(!decel||!DecisionsEnabled)continue;
                DateTime end=LocalUtc(ToRome(c.Time).Date.AddHours(21),true);
                var deadline=new[]{c.Time.AddSeconds(60).AddHours(1),end}.Min();
                SelectVxnPair(now);
                var intent=new OrderIntent{Time=now,Direction=-1,Price=lastPrice,Tp=vxnPair.Tp,Sl=vxnPair.Sl,Deadline=deadline,Detail="P(contractive)>=70%; first upper touch; 60s; deceleration"};
                if(Submit?.Invoke(intent)!=true)continue;
                var ghost=MakeGhost(intent,ExitSelection.VxnPairs,"VXN");
                State.Vxn.Add(ghost.ToSetup());State.Ghosts.Add(ghost);State.LastIntent=now;
            }
        }
        private void EnsureCtDay(DateTime date)
        {
            if(date==ctDay)return;
            if(daily!=null)
            {
                double tr=daily.High-daily.Low;
                if(double.IsFinite(previousDailyClose))tr=Math.Max(tr,Math.Max(Math.Abs(daily.High-previousDailyClose),Math.Abs(daily.Low-previousDailyClose)));
                dailyTrueRanges.Enqueue(tr);while(dailyTrueRanges.Count>15)dailyTrueRanges.Dequeue();
                previousDailyClose=daily.Close;
            }
            ctDay=date;daily=null;pv=vv=0;sessionOpen=0;dailyTrades=0;dayMinutes.Clear();
        }
        private void EnsureRomeDay(DateTime date)
        {
            if(romeDay==date)return;
            romeDay=date;impulseIndicators=new();sessionHigh=double.MinValue;sessionLow=double.MaxValue;
            impulseStarted=false;vxnFeatures.Reset();vxnSessionValid=true;eligible=false;consumed=true;confirmations.Clear();bucket=null;
        }
        private double PriorAtr=>dailyTrueRanges.Count==15?dailyTrueRanges.Average():double.NaN;
        private void AddMinute(Candle b)
        {
            var ct=ToCentral(b.Time);var rt=ToRome(b.Time);
            EnsureCtDay(ct.Date);EnsureRomeDay(rt.Date);
            if(ct.Hour<16)
            {
                if(daily==null){daily=new(){Time=b.Time,Open=b.Open,High=b.High,Low=b.Low,Close=b.Close};sessionOpen=b.Open;}
                else{daily.High=Math.Max(daily.High,b.High);daily.Low=Math.Min(daily.Low,b.Low);daily.Close=b.Close;}
            }
            if(rt.TimeOfDay>=TimeSpan.FromHours(15.5)&&rt.Hour<22)
            {
                impulseIndicators.Add(b);sessionHigh=Math.Max(sessionHigh,b.High);sessionLow=Math.Min(sessionLow,b.Low);
            }
            if(kind==ModelKind.Overnight)
            {
                DateTime od=ct.Hour>=23?ct.Date.AddDays(1):ct.Date;
                if(onDay!=od){onDay=od;onHigh=double.MinValue;onLow=double.MaxValue;onMinutes=orMinutes=0;cashSide=0;orHigh=double.MinValue;orLow=double.MaxValue;}
                int m=ct.Hour*60+ct.Minute;
                if(m>=1380||m<510){onHigh=Math.Max(onHigh,b.High);onLow=Math.Min(onLow,b.Low);onMinutes++;}
                if(m>=510&&m<525)
                {
                    if(orMinutes==0)cashOpen=b.Open;
                    orHigh=Math.Max(orHigh,b.High);orLow=Math.Min(orLow,b.Low);orMinutes++;
                    if(orMinutes==15&&onMinutes>=480)
                    {
                        double third=(onHigh-onLow)/3;
                        cashSide=cashOpen>=onHigh-third?1:cashOpen<=onLow+third?-1:0;
                    }
                }
            }
            int size=kind==ModelKind.Vault?30:kind==ModelKind.Overnight?15:kind==ModelKind.Vxn?5:0;
            if(size==0)return;
            DateTime start=Floor(b.Time,size);
            if(bucket==null||bucket.Time!=start)
            {
                if(bucket!=null)CompleteBucket(bucket,size);
                bucket=new(){Time=start,Open=b.Open,High=b.High,Low=b.Low,Close=b.Close,Volume=b.Volume,Vwap=b.Vwap,Minutes=1};
            }
            else{bucket.High=Math.Max(bucket.High,b.High);bucket.Low=Math.Min(bucket.Low,b.Low);bucket.Close=b.Close;bucket.Volume+=b.Volume;bucket.Vwap=b.Vwap;bucket.Minutes++;}
            if(b.Time.AddMinutes(1)==start.AddMinutes(size)){CompleteBucket(bucket,size);bucket=null;}
        }
        private void CompleteBucket(Candle b,int size)
        {
            if(b.Minutes!=size)return;
            DateTime end=b.Time.AddMinutes(size);var ct=ToCentral(end);var rt=ToRome(b.Time);
            if(kind==ModelKind.Overnight)adx15.Add(b);
            if(kind==ModelKind.Vxn)
            {
                int minute=rt.Hour*60+rt.Minute;
                if(minute<960||minute>=1260)return;
                if(PreviousVxnClose<=0){vxnSessionValid=false;eligible=false;return;}
                if(!vxnSessionValid)return;
                int ix=(minute-960)/5;
                double probability=vxnFeatures.Probability(b,ix,PreviousVxnClose);
                // Source event preprocessing removes last two signal buckets.
                if(ix>57){eligible=false;return;}
                double distance=b.Close*PreviousVxnClose/Math.Sqrt(252)*Math.Sqrt(5.0/390)*assets.Multipliers[ix+1]/100;
                bandStart=end;bandEnd=end.AddMinutes(5);upper=b.Close+distance;lower=b.Close-distance;consumed=false;eligible=probability<=.30;
                if(DecisionsEnabled)Log?.Invoke($"VXN bucket={ix}; P(expansion)={probability:F6}; band={lower:F2}/{upper:F2}");
                return;
            }
            if(!double.IsFinite(PriorAtr))return;
            if(kind==ModelKind.Vault)
            {
                if(!DecisionsEnabled)return;
                if(ct.TimeOfDay<TimeSpan.FromHours(10)||ct.TimeOfDay>=TimeSpan.FromHours(14.5)||Entries(ct.Date)>=3||State.Ghosts.Any(g=>!g.SelectedClosed)||!TickWarmupComplete)return;
                double noise=sessionOpen+.30*PriorAtr;
                if(b.Close<=noise||!double.IsFinite(b.Vwap)||b.Close<=b.Vwap)return;
                EmitVideo(new(){Time=end,Direction=1,Price=b.Close,Tp=40,Sl=75,Deadline=LocalUtc(ct.Date.AddHours(14.5),false),Detail=$"30m close>noise {noise:F2} and exact VWAP {b.Vwap:F2}"});
            }
            else if(kind==ModelKind.Overnight)
            {
                var bs=ToCentral(b.Time);
                string dayKey=ct.Date.ToString("yyyy-MM-dd");
                if(State.FirstOvernightSignalByDate.ContainsKey(dayKey))return;
                if(bs.TimeOfDay<TimeSpan.FromHours(8.75)||end>=LocalUtc(ct.Date.AddHours(14.5),false)||Entries(ct.Date)>=1||cashSide==0||!(adx15.Adx>20))return;
                if(cashSide==1?b.Close<=orHigh:b.Close>=orLow)return;
                // The source research uses the FIRST qualifying bar and breaks
                // the day's scan. Consume it even during historical bootstrap
                // or if execution is rejected; a later qualifying bar is not
                // the same signal and must not be used as a replacement.
                State.FirstOvernightSignalByDate[dayKey]=end;
                string detail=$"first Overnight signal={end:O}; side={cashSide}; overnight={onLow:F2}/{onHigh:F2}; cashOpen={cashOpen:F2}; OR={orLow:F2}/{orHigh:F2}; ADX15={adx15.Adx:F3}; prior ATR15={PriorAtr:F2}";
                if(!DecisionsEnabled){Log?.Invoke("HISTORICAL ONLY: "+detail+"; late entry disabled for this date.");return;}
                double sl=.30*PriorAtr;
                EmitVideo(new(){Time=end,Direction=cashSide,Price=b.Close,Tp=3*sl,Sl=sl,Deadline=LocalUtc(ct.Date.AddHours(14.5),false),Detail=detail});
            }
        }
        private void EmitVideo(OrderIntent intent)
        {
            // Signal closes at the boundary; executable price is the first
            // observed print after it, exactly as in the source tick replay.
            if(incomingTime>=intent.Time){intent.Time=incomingTime;intent.Price=incomingPrice;}
            if(Submit?.Invoke(intent)!=true)return;
            dailyTrades++;State.LastIntent=intent.Time;
            string key=ToCentral(intent.Time).Date.ToString("yyyy-MM-dd");
            State.EntriesByDate[key]=Entries(ToCentral(intent.Time).Date)+1;
            // Preserve max entries and one-position rule in dry-run replay.
            var ghost=new Ghost{Time=intent.Time,Entry=intent.Price,Direction=intent.Direction,Deadline=intent.Deadline,
                ExactTarget=intent.Tp,ExactStop=intent.Sl,Regime=kind.ToString(),
                SelectedTp=(int)Math.Ceiling(intent.Tp),SelectedSl=(int)Math.Ceiling(intent.Sl),Outcomes=new(){new(){Tp=(int)Math.Ceiling(intent.Tp),Sl=(int)Math.Ceiling(intent.Sl)}}};
            State.Ghosts.Add(ghost);
        }
        private int Entries(DateTime date)=>State.EntriesByDate.GetValueOrDefault(date.ToString("yyyy-MM-dd"));
        private void ImpulseTick(DateTime t,double p)
        {
            var rt=ToRome(t);
            if(rt.TimeOfDay<TimeSpan.FromHours(15.5)||rt.Hour>=22)return;
            EnsureRomeDay(rt.Date);
            if(!impulseStarted){impulseOpen=impulseHigh=impulseLow=p;impulseStarted=true;return;}
            impulseHigh=Math.Max(impulseHigh,p);impulseLow=Math.Min(impulseLow,p);
            double range=impulseHigh-impulseLow;
            if(range<40)return;
            double body=p-impulseOpen;
            impulseStarted=false; // next tick begins the next nonoverlapping segment
            if(Math.Abs(body)/range<.75||body==0||!(impulseIndicators.Adx>=30&&impulseIndicators.Adx<35))return;
            double sr=sessionHigh-sessionLow;
            if(sr<239||sr>407||!double.IsFinite(impulseIndicators.Atr))return;
            var a=State.Atr.Where(x=>x.Time<t&&x.Time>=t.AddDays(-90)).Select(x=>x.Atr).ToArray();
            double atr=impulseIndicators.Atr;
            string regime=a.Length<20?"NORMAL":atr<Stats.Quantile(a,1.0/3)?"LOW":atr>Stats.Quantile(a,2.0/3)?"HIGH":"NORMAL";
            if(DecisionsEnabled&&!State.Atr.Any(x=>x.Time==t))State.Atr.Add(new(){Time=t,Atr=atr});
            bool busy=State.Ghosts.Any(g=>g.Regime!="VXN"&&!g.SelectedClosed);
            if(!DecisionsEnabled||busy)return;
            var pair=ExitSelection.Impulse(State,t,regime);
            var intent=new OrderIntent{Time=t,Direction=body>0?1:-1,Price=p,Tp=pair.Tp,Sl=pair.Sl,Detail=$"range40 body>=75%; ADX={impulseIndicators.Adx:F3}; sessionRange={sr:F2}; regime={regime}"};
            if(Submit?.Invoke(intent)!=true)return;
            var ghost=MakeGhost(intent,ExitSelection.All,regime);
            State.Impulse.Add(ghost.ToSetup());State.Ghosts.Add(ghost);State.LastIntent=t;
        }
        private static Ghost MakeGhost(OrderIntent i,(int Tp,int Sl)[] pairs,string regime)=>new()
        {
            Time=i.Time,Entry=i.Price,Direction=i.Direction,Deadline=i.Deadline,Regime=regime,SelectedTp=(int)i.Tp,SelectedSl=(int)i.Sl,
            Outcomes=pairs.Select(x=>new Outcome{Tp=x.Tp,Sl=x.Sl}).ToList()
        };
        private void SelectVxnPair(DateTime now)
        {
            DateTime local=ToRome(now);
            var quarter=LocalUtc(new DateTime(local.Year,(local.Month-1)/3*3+1,1),true);
            if(quarter==selectionQuarter)return;
            vxnPair=ExitSelection.Vxn(State,quarter);selectionQuarter=quarter;
            Log?.Invoke($"VXN expanding quarterly WF: TP={vxnPair.Tp} SL={vxnPair.Sl}; training before {quarter:O}");
        }
    }
}
