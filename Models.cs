using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.IO;

namespace QuantResearch.Autonomous
{
    public sealed class Candle
    {
        public DateTime Time { get; set; }
        public double Open { get; set; }
        public double High { get; set; }
        public double Low { get; set; }
        public double Close { get; set; }
        public double Volume { get; set; }
        public double Vwap { get; set; } = double.NaN;
        public int Minutes { get; set; } = 1;
    }
    public sealed class Outcome
    {
        public int Tp { get; set; }
        public int Sl { get; set; }
        public double Net { get; set; }
        public DateTime Exit { get; set; }
    }
    public sealed class Setup
    {
        public DateTime Time { get; set; }
        public string Regime { get; set; } = "NORMAL";
        public List<Outcome> Outcomes { get; set; } = new();
    }
    public sealed class AtrSample
    {
        public DateTime Time { get; set; }
        public double Atr { get; set; }
    }
    public sealed class FrozenAssets
    {
        public string Build { get; set; }
        public string[] Features { get; set; }
        public double[] Median { get; set; }
        public double[] Mean { get; set; }
        public double[] Scale { get; set; }
        public double[] Coef { get; set; }
        public double Intercept { get; set; }
        public double[] Multipliers { get; set; }
        public List<Setup> ImpulseSeed { get; set; } = new();
        public List<Setup> VxnSeed { get; set; } = new();
        public List<AtrSample> AtrSeed { get; set; } = new();
        public static FrozenAssets Read(string path) => JsonSerializer.Deserialize<FrozenAssets>(File.ReadAllText(path));
    }
    public sealed class Wilder
    {
        public double Atr { get; private set; } = double.NaN;
        public double Adx { get; private set; } = double.NaN;
        private double tr, plus, minus, dxMean;
        private int count, dxCount;
        private Candle previous;
        public void Add(Candle b)
        {
            double range = b.High - b.Low;
            double p = 0, m = 0;
            if (previous != null)
            {
                range = Math.Max(range, Math.Max(Math.Abs(b.High-previous.Close), Math.Abs(b.Low-previous.Close)));
                double up=b.High-previous.High, down=previous.Low-b.Low;
                p = up>down && up>0 ? up : 0;
                m = down>up && down>0 ? down : 0;
            }
            const double a=1.0/14;
            tr=count==0 ? range : tr*(1-a)+range*a;
            plus=count==0 ? p : plus*(1-a)+p*a;
            minus=count==0 ? m : minus*(1-a)+m*a;
            count++;
            if (count>=14)
            {
                Atr=tr;
                if (plus+minus>0)
                {
                    double dx=100*Math.Abs(plus-minus)/(plus+minus);
                    dxMean=dxCount==0 ? dx : dxMean*(1-a)+dx*a;
                    if (++dxCount>=14) Adx=dxMean;
                }
            }
            previous=b;
        }
    }
    public static class Stats
    {
        public static double Quantile(IEnumerable<double> source,double q)
        {
            var a=source.Where(double.IsFinite).OrderBy(x=>x).ToArray();
            if(a.Length==0)return double.NaN;
            double ix=(a.Length-1)*q; int lo=(int)ix;
            return a[lo]+(a[Math.Min(lo+1,a.Length-1)]-a[lo])*(ix-lo);
        }
        public static double Sd(double[] a)
        {
            if(a.Length<2)return 0;
            double mean=a.Average(); return Math.Sqrt(a.Sum(x=>(x-mean)*(x-mean))/(a.Length-1));
        }
    }
    public sealed class VxnFeatures
    {
        private readonly FrozenAssets assets;
        private readonly List<double> ratios=new(), directions=new(), above=new();
        private double sessionOpen;
        private int aboveStreak, directionStreak, previousDirection;
        public VxnFeatures(FrozenAssets a){assets=a;}
        public void Reset(){ratios.Clear();directions.Clear();above.Clear();aboveStreak=directionStreak=previousDirection=0;}
        public double Probability(Candle b,int bucket,double vxn)
        {
            double pred=b.Open*vxn/Math.Sqrt(252)*Math.Sqrt(5.0/390)*assets.Multipliers[bucket]/100;
            double range=b.High-b.Low, body=b.Close-b.Open, rr=range/pred;
            int dir=body<0 ? -1:1;
            double ab=rr>1 ? 1:0;
            if(ratios.Count==0)sessionOpen=b.Open;
            aboveStreak=ab==1 ? aboveStreak+1:0;
            directionStreak=dir==previousDirection ? directionStreak+1:1;
            double lag(List<double> a,int n)=>a.Count>=n?a[a.Count-n]:double.NaN;
            double[] r4=ratios.TakeLast(3).Append(rr).ToArray();
            double[] d4=directions.TakeLast(3).Append(dir).ToArray();
            double[] a4=above.TakeLast(3).Append(ab).ToArray();
            double f=bucket/60.0;
            double[] x={f,Math.Sin(2*Math.PI*f),Math.Cos(2*Math.PI*f),vxn,pred,rr,body/pred,
                range>0?body/range:double.NaN,(b.High-Math.Max(b.Open,b.Close))/pred,
                (Math.Min(b.Open,b.Close)-b.Low)/pred,range>0?(b.Close-b.Low)/range:double.NaN,
                dir,ab,lag(ratios,1),lag(ratios,2),lag(ratios,3),lag(directions,1),lag(directions,2),lag(directions,3),
                lag(above,1),lag(above,2),lag(above,3),aboveStreak,dir*directionStreak,
                a4.Sum(),d4.Sum(),r4.Average(),(above.Sum()+ab)/(above.Count+1),(b.Close-sessionOpen)/pred};
            double score=assets.Intercept;
            for(int i=0;i<x.Length;i++)score+=((double.IsFinite(x[i])?x[i]:assets.Median[i])-assets.Mean[i])/assets.Scale[i]*assets.Coef[i];
            ratios.Add(rr); directions.Add(dir); above.Add(ab); previousDirection=dir;
            return 1/(1+Math.Exp(-score));
        }
    }
    public sealed class Ghost
    {
        public DateTime Time {get;set;}
        public DateTime Deadline {get;set;}=DateTime.MaxValue;
        public double Entry {get;set;}
        public int Direction {get;set;}
        public string Regime {get;set;}="NORMAL";
        public int SelectedTp {get;set;}
        public int SelectedSl {get;set;}
        public double ExactTarget {get;set;}
        public double ExactStop {get;set;}
        public List<Outcome> Outcomes {get;set;}=new();
        public void Tick(DateTime t,double p,bool stopAtLevel)
        {
            double move=Direction*(p-Entry);
            foreach(var o in Outcomes.Where(x=>x.Exit==default))
            {
                double tp=ExactTarget>0?ExactTarget:o.Tp, sl=ExactStop>0?ExactStop:o.Sl;
                if(move>=tp){o.Net=tp-.5;o.Exit=t;}
                else if(move<=-sl){o.Net=(stopAtLevel?-sl:move)-.5;o.Exit=t;}
                else if(t>=Deadline){o.Net=move-.5;o.Exit=t;}
            }
        }
        public bool SelectedClosed=>Outcomes.Any(o=>o.Tp==SelectedTp&&o.Sl==SelectedSl&&o.Exit!=default);
        public bool AllClosed=>Outcomes.All(o=>o.Exit!=default);
        public Setup ToSetup()=>new(){Time=Time,Regime=Regime,Outcomes=Outcomes};
    }
    public sealed class LearningState
    {
        public List<Setup> Impulse {get;set;}=new();
        public List<Setup> Vxn {get;set;}=new();
        public List<AtrSample> Atr {get;set;}=new();
        public List<Ghost> Ghosts {get;set;}=new();
        public DateTime LastIntent {get;set;}
        public Dictionary<string,int> EntriesByDate {get;set;}=new();
        public Dictionary<string,DateTime> FirstOvernightSignalByDate {get;set;}=new();
    }
    public sealed class ExitSelection
    {
        public static readonly (int Tp,int Sl)[] Low={(5,15),(10,15),(10,20),(10,30),(15,20),(15,30)};
        public static readonly (int Tp,int Sl)[] Normal={(10,20),(10,30),(15,25),(15,30),(15,40),(20,30),(20,40)};
        public static readonly (int Tp,int Sl)[] High={(10,30),(15,30),(15,40),(20,30),(20,40),(20,45),(25,40),(25,45)};
        public static (int Tp,int Sl)[] All=>Low.Concat(Normal).Concat(High).Distinct().OrderBy(x=>x.Tp).ThenBy(x=>x.Sl).ToArray();
        public static (int Tp,int Sl) Impulse(LearningState s,DateTime now,string regime)
        {
            var menu=regime=="LOW"?Low:regime=="HIGH"?High:Normal;
            var scores=new List<(double Score,int Tp,int Sl)>();
            foreach(var pair in menu)
            {
                double[] a=s.Impulse.Where(x=>x.Time<now&&x.Time>=now.AddDays(-90)&&x.Regime==regime)
                    .SelectMany(x=>x.Outcomes).Where(x=>x.Tp==pair.Tp&&x.Sl==pair.Sl&&x.Exit<now&&x.Exit!=default).Select(x=>x.Net).ToArray();
                if(a.Length>=8)scores.Add((a.Average()-.5*Stats.Sd(a)/Math.Sqrt(a.Length),pair.Tp,pair.Sl));
            }
            if(scores.Count==0)return(10,30);
            var best=scores.OrderByDescending(x=>x.Score).ThenBy(x=>x.Sl).ThenByDescending(x=>x.Tp).First();
            return(best.Tp,best.Sl);
        }
        public static readonly (int Tp,int Sl)[] VxnPairs=Enumerable.Range(0,6).SelectMany(t=>Enumerable.Range(0,11).Select(z=>(10+2*t,10+2*z))).ToArray();
        public static (int Tp,int Sl) Vxn(LearningState s,DateTime trainEnd)
        {
            var data=s.Vxn.Where(x=>x.Time<trainEnd).SelectMany(x=>x.Outcomes).ToArray();
            var means=new Dictionary<(int,int),double>();
            foreach(var pair in VxnPairs)
            {
                var a=data.Where(x=>x.Tp==pair.Tp&&x.Sl==pair.Sl).Select(x=>x.Net).ToArray();
                if(a.Length==0)return(12,24);
                means[pair]=a.Average();
            }
            var ranks=new List<(double Q,double Mean,double Pf,int Tp,int Sl)>();
            foreach(var tp in new[]{12,14,16,18})foreach(var sl in new[]{12,14,16,18,20,22,24,26,28})
            {
                var neighbors=means.Where(x=>Math.Abs(x.Key.Item1-tp)<=2&&Math.Abs(x.Key.Item2-sl)<=2).Select(x=>x.Value).ToArray();
                var cell=data.Where(x=>x.Tp==tp&&x.Sl==sl).Select(x=>x.Net).ToArray();
                double loss=-cell.Where(x=>x<0).Sum();
                ranks.Add((Stats.Quantile(neighbors,.25),neighbors.Average(),loss>0?cell.Where(x=>x>0).Sum()/loss:double.PositiveInfinity,tp,sl));
            }
            var top=ranks.OrderByDescending(x=>x.Q).ThenByDescending(x=>x.Mean).ThenByDescending(x=>x.Pf).ThenBy(x=>x.Tp).ThenBy(x=>x.Sl).First();
            return(top.Tp,top.Sl);
        }
    }
}
