using System;
using System.IO;
using System.Globalization;
using System.Text.Json;

namespace QuantResearch.Autonomous
{
    public sealed class DailyVxnSnapshot
    {
        public string ForDate {get;set;}
        public string CloseDate {get;set;}
        public double Close {get;set;}
        public DateTime UpdatedUtc {get;set;}
        public string Source {get;set;}
        public bool ValidFor(DateTime date)
        {
            return ForDate==date.ToString("yyyy-MM-dd")&&Close>0&&double.IsFinite(Close)&&
                DateTime.TryParseExact(CloseDate,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var closeDate)&&
                closeDate<date&&date-closeDate<=TimeSpan.FromDays(5);
        }
        public static DailyVxnSnapshot Read(string path,DateTime date)
        {
            if(!File.Exists(path))return null;
            var snapshot=JsonSerializer.Deserialize<DailyVxnSnapshot>(File.ReadAllText(path));
            return snapshot?.ValidFor(date)==true?snapshot:null;
        }
        public void Write(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp=path+".tmp."+Guid.NewGuid().ToString("N");
            File.WriteAllText(temp,JsonSerializer.Serialize(this));File.Move(temp,path,true);
        }
    }
}
