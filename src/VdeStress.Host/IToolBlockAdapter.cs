using System;
using System.Collections.Generic;
using VdeStress.Common;

namespace VdeStress.Host
{
    public struct ToolNodeTiming
    {
        public string ToolPath;
        public string ToolType;
        public bool IsBlock;
        public double TotalMs;
        public double ProcessingMs;
    }

    public class ToolRunCapture
    {
        public string RootStatus { get; set; } = "Accept";
        public string Outcome { get; set; } = "OK"; // OK | Reject | ToolException | RootException
        public string Message { get; set; } = "";
        public string Error { get; set; } = "";
        /// <summary>QPC directly before and after the project ran, excluding everything this tool does around it.</summary>
        public long QpcRunStart { get; set; }
        public long QpcRunEnd { get; set; }
        public int NodesTotal { get; set; }
        public int NodesNonAccept { get; set; }
        public Dictionary<string, string> NodeStatuses { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public List<ToolNodeTiming> NodeTimings { get; set; } = new List<ToolNodeTiming>();
        public Dictionary<string, string> ScalarValues { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public Dictionary<string, double?> ScalarNumerics { get; set; } = new Dictionary<string, double?>(StringComparer.Ordinal);
        public List<string> UncheckedNonScalarOutputs { get; set; } = new List<string>();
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
        void EnablePerToolTimeline(ToolTimelineLedger ledger);
        ToolRunCapture ExecuteOnce(int seq, bool extractOutputs);
        /// <summary>Creates the VDE InsRecord for display rendering when --with-render is enabled; null when unsupported.</summary>
        object CreateLastRunRecord();
        /// <summary>Also read images, geometry and lists. Slow, so only for comparing results.</summary>
        bool ReadAllOutputs { get; set; }
        /// <summary>Sets a free input terminal or a property, written as "tool path.name".</summary>
        /// <exception cref="System.IO.InvalidDataException">There is no such input, or it does not take this.</exception>
        void SetInput(string target, string value, bool isFile);
        /// <summary>Puts back everything SetInput changed.</summary>
        void ResetInputs();
        void ReleaseAllReferences();
    }
}
