using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Tools;
using FlaUI.UIA3;
using Xunit;

namespace VdeStress.UiTests
{
    /// <summary>
    /// End-to-end FlaUI.UIA3 desktop tests inspired by MinimalWindowsDev/wpf-ui-testing-demo.
    /// Exercises both VdeStress.MockUi.exe (mirroring InsWorks.VDE.exe AutomationIds) and VdeStress.Gui.exe.
    /// </summary>
    public class DesktopUiFlaUiTests
    {
        private static string DistExe(string exeName)
        {
            var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            for (int up = 0; up < 7 && dir != null; up++, dir = dir.Parent)
            {
                string cand = Path.Combine(dir.FullName, "dist", exeName);
                if (File.Exists(cand)) return cand;
            }
            throw new FileNotFoundException($"未找到 {exeName}，请先运行 build.ps1 生成 dist/。", exeName);
        }

        [Fact]
        public async Task MockVdeUi_RunButton_and_EditorDialog_work_cleanly_via_FlaUI3()
        {
            string exe = DistExe("VdeStress.MockUi.exe");
            using (var app = Application.Launch(exe))
            using (var automation = new UIA3Automation())
            {
                try
                {
                    var win = Retry.WhileNull(() => app.GetMainWindow(automation, TimeSpan.FromSeconds(5)), TimeSpan.FromSeconds(10)).Result;
                    Assert.NotNull(win);

                    var runBtn = win.FindFirstDescendant(cf => cf.ByAutomationId("RunButton")).AsButton();
                    var statusText = win.FindFirstDescendant(cf => cf.ByAutomationId("OperatorRunStatus")).AsLabel();
                    Assert.NotNull(runBtn);
                    Assert.NotNull(statusText);
                    Assert.Equal("Waiting...", statusText.Text);

                    runBtn.Invoke();
                    Retry.WhileTrue(() => statusText.Text == "Waiting...", TimeSpan.FromSeconds(3));
                    Assert.Contains("Accept (#1)", statusText.Text);

                    // Open modal ToolBlock Settings editor dialog asynchronously so ShowDialog doesn't block UIA
                    var settingsBtn = win.FindFirstDescendant(cf => cf.ByAutomationId("ToolsTolbSettings")).AsButton();
                    Assert.NotNull(settingsBtn);
                    var openTask = Task.Run(() => settingsBtn.Invoke());
                    var dlg = Retry.WhileNull(() => win.ModalWindows.FirstOrDefault(), TimeSpan.FromSeconds(5)).Result;
                    Assert.NotNull(dlg);

                    var closeBtn = dlg.FindFirstDescendant(cf => cf.ByAutomationId("CloseEditorButton")).AsButton();
                    Assert.NotNull(closeBtn);
                    closeBtn.Invoke();
                    Retry.WhileTrue(() => win.ModalWindows.Length > 0, TimeSpan.FromSeconds(3));
                    await Task.WhenAny(openTask, Task.Delay(TimeSpan.FromSeconds(3)));
                    Assert.Empty(win.ModalWindows);
                }
                finally
                {
                    if (!app.HasExited) app.Close();
                }
            }
        }

        [Fact]
        public void WorkbenchGui_switches_modes_including_DisplayAb_and_UiTest()
        {
            string exe = DistExe("VdeStress.Gui.exe");
            string tmpCfg = Path.Combine(Path.GetTempPath(), "vdes_flaui_cfg_" + Guid.NewGuid().ToString("N") + ".json");
            using (var app = Application.Launch(exe, $"--settings \"{tmpCfg}\""))
            using (var automation = new UIA3Automation())
            {
                try
                {
                    var win = Retry.WhileNull(
                        () => app.GetAllTopLevelWindows(automation).FirstOrDefault() ?? app.GetMainWindow(automation, TimeSpan.FromSeconds(2)),
                        TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(250)).Result;
                    Assert.NotNull(win);

                    var optDisplay = Retry.WhileNull(() => win.FindFirstDescendant(cf => cf.ByAutomationId("OptDisplayAb")), TimeSpan.FromSeconds(10)).Result;
                    var optUi = win.FindFirstDescendant(cf => cf.ByAutomationId("OptUiTest"));
                    Assert.NotNull(optDisplay);
                    Assert.NotNull(optUi);

                    optUi.AsRadioButton().IsChecked = true;
                    var combo = Retry.WhileNull(() => win.FindFirstDescendant(cf => cf.ByAutomationId("CmbUiScenario")), TimeSpan.FromSeconds(3)).Result;
                    Assert.NotNull(combo);
                }
                finally
                {
                    if (!app.HasExited) app.Close();
                    try { if (File.Exists(tmpCfg)) File.Delete(tmpCfg); } catch { }
                }
            }
        }
    }
}
