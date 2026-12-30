using System.Windows;
using System.Windows.Input;

namespace VdeStress.MockUi
{
    public partial class EditorDialogWindow : Window
    {
        // Simulated editor view-model / image cache buffer held by the Window instance
        private readonly byte[] _editorBuffer;

        public EditorDialogWindow(string title, int cycle, bool allocateHeavyBuffer)
        {
            InitializeComponent();
            Title = title;
            TxtEditorHeader.Text = title;
            TxtCycleInfo.Text = $"编辑窗打开次数：#{cycle}";
            if (allocateHeavyBuffer)
            {
                _editorBuffer = new byte[2 * 1024 * 1024]; // 2 MiB per leaked window
                for (int i = 0; i < _editorBuffer.Length; i += 4096) _editorBuffer[i] = (byte)(cycle & 0xFF);
            }
        }

        private void CloseEditorButton_Click(object sender, RoutedEventArgs e) => Close();

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) Close();
        }
    }
}
