using System;
using System.Collections.Generic;
using VdeStress.Common;

namespace VdeStress.Host
{
    public class ToolRunCapture
    {
        public string RootStatus { get; set; } = "Accept";
        public string Outcome { get; set; } = "OK"; // OK | Reject | ToolException | RootException
        public string Message { get; set; } = "";
        public string Error { get; set; } = "";
        public int NodesTotal { get; set; }
        public int NodesNonAccept { get; set; }
        public Dictionary<string, string> NodeStatuses { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public Dictionary<string, string> ScalarValues { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public Dictionary<string, double?> ScalarNumerics { get; set; } = new Dictionary<string, double?>(StringComparer.Ordinal);
        public List<string> UncheckedNonScalarOutputs { get; set; } = new List<string>();
    }

    public class PerToolDeltaRecord
    {
        public int Seq { get; set; }
        public string ToolPath { get; set; } = "";
        public string ToolType { get; set; } = "";
        public int ThreadId { get; set; }
        public long QpcStart { get; set; }
        public long QpcEnd { get; set; }
        public double ElapsedMs { get; set; }
        public long PrivateBytesDelta { get; set; }
        public long ManagedBytesDelta { get; set; }
        public int HandleDelta { get; set; }
    }

    public interface IToolBlockAdapter : IDisposable
    {
        string TargetKind { get; }
        string EngineVersion { get; }
        List<string> LoadedAssemblies { get; }
        bool ToolCallbacksSupported { get; }

        void InitializeAndLoad(StressConfig config, string workingProjectPath);
        PreflightReport InspectProject(StressConfig config, string projectPath);
        void ApplyDisabledTools(IEnumerable<string> disabledToolPaths);
        void EnablePerToolTimeline(bool enable, Action<PerToolDeltaRecord> onToolFinished);
        ToolRunCapture ExecuteOnce(int seq, bool extractOutputs);
        void ReleaseAllReferences();
    }
}
