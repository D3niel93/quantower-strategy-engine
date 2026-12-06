using System;
using QuantResearch.Autonomous;
static class CoreChecks {
    static void Check(bool value,string label) {
        if(!value)throw new Exception(label);
        Console.WriteLine("PASS "+label);
    }
    static void Main() {
        DateTime today=new(2025,1,7);
        Check(new DailyVxnSnapshot{ForDate="2025-01-07",CloseDate="2025-01-06",Close=20}.ValidFor(today),"prior-day snapshot");
        Check(!new DailyVxnSnapshot{ForDate="2025-01-07",CloseDate="2025-01-07",Close=20}.ValidFor(today),"same-day lookahead blocked");
        Check(!new DailyVxnSnapshot{ForDate="2025-01-07",CloseDate="2024-12-01",Close=20}.ValidFor(today),"stale snapshot blocked");
        var state=new LearningState();
        Check(ExitSelection.Impulse(state,today,"NORMAL")== (10,30),"cold-start fallback");
        for(int i=0;i<8;i++)state.Impulse.Add(new Setup{Time=today.AddDays(-1),Regime="NORMAL",
            Outcomes=new(){new Outcome{Tp=20,Sl=40,Net=1000,Exit=today.AddMinutes(1)}}});
        Check(ExitSelection.Impulse(state,today,"NORMAL")== (10,30),"future outcomes excluded");
        foreach(var s in state.Impulse)s.Outcomes[0].Exit=today.AddMinutes(-1);
        Check(ExitSelection.Impulse(state,today,"NORMAL")== (20,40),"completed outcomes eligible");
        var w=new Wilder();
        for(int i=0;i<30;i++)w.Add(new Candle{Time=today.AddMinutes(i),Open=100,High=101,Low=99,Close=100});
        Check(Math.Abs(w.Atr-2)<1e-10,"Wilder ATR constant range");
        state.FirstOvernightSignalByDate["2025-01-07"]=today.AddHours(15);
        Check(state.FirstOvernightSignalByDate.Count==1,"first-signal state schema");
        Console.WriteLine("Synthetic core checks only; no broker orders, no full-history certification.");
    }
}
