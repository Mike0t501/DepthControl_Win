using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DepthControl.Desktop;

/// <summary>Renders the real WPF visual tree for deterministic offline layout inspection.</summary>
internal static class PreviewRenderer
{
    public static void Attach(Window window, TabControl tabs)
    {
        var args = Environment.GetCommandLineArgs();
        var argument = Array.IndexOf(args, "--render-preview");
        if (argument < 0 || argument + 1 == args.Length) return;
        var directory = Path.GetFullPath(args[argument + 1]);
        if (args.Contains("--preview-min-size")) { window.Width = 1100; window.Height = 740; }
        window.Loaded += async (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(directory);
                var names = new[] { "01-control-monitor", "02-calibration", "03-settings", "04-log", "05-depth-test", "06-prescription" };
                if (tabs.Items.Count != names.Length)
                    throw new InvalidOperationException("Preview names must match the desktop tabs.");
                var monitor = window.FindName("DepthMonitor") as DepthMonitorPanel
                    ?? throw new InvalidOperationException("The depth dashboard monitor is missing.");
                for (var index = 0; index < names.Length; index++)
                {
                    tabs.SelectedIndex = index;
                    if (index == 5 && window is MainWindow main)
                    {
                        await main.Prescription.LoadDemoAsync();
                        if (main.Prescription.Layer == null) throw new InvalidOperationException(main.Prescription.Message.Text);
                    }
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                    Capture(window, Path.Combine(directory, names[index] + ".png"));
                    if (index == 0)
                    {
                        monitor.ShowResearchPreview();
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        Capture(window, Path.Combine(directory, names[index] + "-research.png"));
                        monitor.ShowConfigurationPreview();
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        Capture(window, Path.Combine(directory, names[index] + "-configuration.png"));
                        monitor.ShowProvisionPreview();
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        Capture(window, Path.Combine(directory, names[index] + "-provision.png"));
                        monitor.ShowOverviewPreview();
                    }
                }
            }
            catch (Exception e) { File.WriteAllText(Path.Combine(directory, "render-error.txt"), e.ToString()); }
            finally { window.Close(); }
        };
    }

    internal static void Capture(Window window, string path)
    {
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        var width = (int)Math.Ceiling(content.ActualWidth + content.Margin.Left + content.Margin.Right);
        var height = (int)Math.Ceiling(content.ActualHeight + content.Margin.Top + content.Margin.Bottom);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var drawing = background.RenderOpen()) drawing.DrawRectangle(window.Background, null, new Rect(0, 0, width, height));
        bitmap.Render(background);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path); encoder.Save(stream);
    }
}
