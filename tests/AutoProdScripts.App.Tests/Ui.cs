using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.Services;
using AutoProdScripts.Themes;

namespace AutoProdScripts.AppTests;

public sealed class FakeSecrets : ISecretStore
{
    public Dictionary<string, string> Items { get; } = [];
    public bool TrySave(string key, string secret) { Items[key] = secret; return true; }
    public string? Load(string key) => Items.GetValueOrDefault(key);
    public void Delete(string key) => Items.Remove(key);
}

/// <summary>
/// Один поток окна на все тесты. Папки и пароли приложения подменяются при загрузке сборки,
/// то есть раньше любого теста: настоящие данные пользователя не трогаются. Окна показываются за краем экрана.
/// </summary>
internal static class Ui
{
    private static readonly TaskCompletionSource<Dispatcher> Ready = new();

    public static string Data { get; } = Path.Combine(Path.GetTempPath(), "aps-app-" + Guid.NewGuid().ToString("N"));
    public static FakeSecrets Secrets { get; } = new();

#pragma warning disable CA2255 // Инициализатор модуля здесь и нужен: раньше него к App обратиться нельзя.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Redirect()
    {
        AppPaths.Redirect(Data, Secrets);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                Directory.Delete(Data, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        };
    }

    static Ui()
    {
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var app = new AutoProdScripts.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.InitializeComponent();
            Ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    public static async Task Run(Func<Task> test)
    {
        var dispatcher = await Ready.Task;
        await (await dispatcher.InvokeAsync(test)).WaitAsync(TimeSpan.FromSeconds(90));
    }

    public static Task Run(Action test) => Run(() =>
    {
        test();
        return Task.CompletedTask;
    });

    public static async Task Idle() => await Dispatcher.Yield(DispatcherPriority.ContextIdle);

    public static async Task Until(Func<bool> done, string what)
    {
        for (var i = 0; !done(); i++)
        {
            Assert.True(i < 1000, "Не дождались: " + what);
            await Task.Delay(20);
        }
    }

    /// <summary>Показать за краем экрана, не забирая фокус у пользователя.</summary>
    public static async Task<Window> Show(FrameworkElement content, double width, double height)
    {
        var window = content as Window ?? new Window { Content = content, WindowStyle = WindowStyle.None };
        if (content is not Window)
            window.SetResourceReference(Control.BackgroundProperty, "BgBrush");
        window.WindowState = WindowState.Normal;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        (window.Left, window.Top, window.Width, window.Height) = (-20000, -20000, width, height);
        window.ShowInTaskbar = window.ShowActivated = false;
        window.Show();
        await Idle();
        return window;
    }

    /// <summary>Снимок окна в каждой теме. На диск — только если задана папка APS_SNAPSHOTS.</summary>
    public static async Task Snapshots(Window window, string name)
    {
        foreach (var theme in Enum.GetValues<AppTheme>())
        {
            ThemeService.Apply(theme);
            await Idle();
            var root = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
            var image = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            image.Render(root);
            var pixels = new byte[image.PixelWidth * image.PixelHeight * 4];
            image.CopyPixels(pixels, image.PixelWidth * 4, 0);
            Assert.True(pixels.Chunk(4).Select(p => BitConverter.ToInt32(p)).Distinct().Take(20).Count() == 20, "Пустой снимок: " + name);
            if (Environment.GetEnvironmentVariable("APS_SNAPSHOTS") is not { Length: > 0 } folder)
                continue;
            Directory.CreateDirectory(folder);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(folder, $"{name}-{theme}.png"));
            encoder.Save(file);
        }

        ThemeService.Apply(AppTheme.Dark);
    }

    public static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found)
                yield return found;
            foreach (var inner in All<T>(child))
                yield return inner;
        }
    }

    public static string Text(RichTextBox box) => new TextRange(box.Document.ContentStart, box.Document.ContentEnd).Text;

    /// <summary>Содержимое всех файлов папки в обеих кодировках.</summary>
    public static string Files(string directory)
    {
        var text = new StringBuilder();
        foreach (var file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            text.Append(Encoding.UTF8.GetString(copy.ToArray())).Append(Encoding.Unicode.GetString(copy.ToArray()));
        }

        return text.ToString();
    }
}
