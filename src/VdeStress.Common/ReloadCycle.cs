using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace VdeStress.Common
{
    /// <summary>One "load, run, close" of a reload test. Memory is read after a forced collection.</summary>
    public class ReloadCycleRecord
    {
        public const string FileName = "reload-cycles.csv";
        public const string Header = "cycle,runs,load_s,open_private_bytes,closed_private_bytes,closed_managed_bytes,closed_handles,closed_gdi,closed_user";

        public int Cycle { get; set; }
        public int Runs { get; set; }
        public double LoadSeconds { get; set; }
        public long OpenPrivateBytes { get; set; }
        public long ClosedPrivateBytes { get; set; }
        public long ClosedManagedBytes { get; set; }
        public int ClosedHandles { get; set; }
        public int ClosedGdi { get; set; }
        public int ClosedUser { get; set; }

        public string ToCsv() => string.Format(CultureInfo.InvariantCulture, "{0},{1},{2:F3},{3},{4},{5},{6},{7},{8}",
            Cycle, Runs, LoadSeconds, OpenPrivateBytes, ClosedPrivateBytes, ClosedManagedBytes, ClosedHandles, ClosedGdi, ClosedUser);

        public static List<ReloadCycleRecord> Read(string path)
        {
            var list = new List<ReloadCycleRecord>();
            if (!File.Exists(path)) return list;
            foreach (string line in File.ReadAllLines(path, Encoding.UTF8).Skip(1))
            {
                var f = line.Split(',');
                if (f.Length < 9) continue; // cut off by a crash
                long L(int i) => long.TryParse(f[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : 0;
                list.Add(new ReloadCycleRecord
                {
                    Cycle = (int)L(0), Runs = (int)L(1), LoadSeconds = double.TryParse(f[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double s) ? s : 0,
                    OpenPrivateBytes = L(3), ClosedPrivateBytes = L(4), ClosedManagedBytes = L(5),
                    ClosedHandles = (int)L(6), ClosedGdi = (int)L(7), ClosedUser = (int)L(8)
                });
            }
            return list;
        }
    }

    public class ReloadReport
    {
        public List<ReloadCycleRecord> Cycles { get; set; } = new List<ReloadCycleRecord>();
        /// <summary>The first loads also pay for libraries and pools that stay for good. They are shown, not judged.</summary>
        public int SkippedCycles { get; set; }
        public bool Evaluated { get; set; }
        public double ResidueMiBPerCycle { get; set; }
        public double CiLowMiBPerCycle { get; set; }
        public double CiHighMiBPerCycle { get; set; }
        public double AllowedMiBPerCycle { get; set; }
        public double ManagedMiBPerCycle { get; set; }
        public double HandlesPerCycle { get; set; }
        public double GdiPerCycle { get; set; }
        public double UserPerCycle { get; set; }
        /// <summary>What closing the project normally gives back.</summary>
        public double TypicalReleaseMiB { get; set; }
        public double TypicalLoadSeconds { get; set; }
    }
}
