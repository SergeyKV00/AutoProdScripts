using System.Windows;
using System.Windows.Controls;
using AutoProdScripts.Core.Ai;
using AutoProdScripts.Views;
using AutoProdScripts.Views.Assistant;

namespace AutoProdScripts.AppTests;

/// <summary>Подтверждение запроса из чата: то же окно, что у сервера MCP, но в этом процессе. Окно ненадолго появляется на экране.</summary>
public sealed class WindowConfirmationTests
{
    private static readonly AiConfirmRequest Request = new(Guid.NewGuid(), "Учебная", "База", "SELECT 1", [], [], null, 60);

    private static List<AiConfirmWindow> Windows => Application.Current.Windows.OfType<AiConfirmWindow>().ToList();

    [Fact]
    public Task ButtonGivesAnswer() => Ui.Run(async () =>
    {
        foreach (var (press, expected) in new[] { (true, AiConfirmAnswer.Allowed), (false, AiConfirmAnswer.Denied) })
        {
            // Чат спрашивает из фонового потока.
            var asking = Task.Run(() => new WindowConfirmation().AskAsync(Request, CancellationToken.None));
            await Ui.Until(() => Windows.Count == 1, "окно подтверждения");
            Assert.False(asking.IsCompleted);
            if (press)
                Ui.All<Button>(Windows[0]).Single(b => b.Content is string text && text.StartsWith("Выполнить")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            else
                Windows[0].Close();
            Assert.Equal(expected, await asking);
            Assert.Empty(Windows);
        }
    });

    [Fact]
    public Task StoppingClosesWindowAndDenies() => Ui.Run(async () =>
    {
        using var stop = new CancellationTokenSource();
        var asking = Task.Run(() => new WindowConfirmation().AskAsync(Request, stop.Token));
        await Ui.Until(() => Windows.Count == 1, "окно подтверждения");
        await stop.CancelAsync();
        Assert.Equal(AiConfirmAnswer.Denied, await asking);
        Assert.Empty(Windows);

        Assert.Equal(AiConfirmAnswer.Denied, await Task.Run(() => new WindowConfirmation().AskAsync(Request, stop.Token)));
        Assert.Empty(Windows);
    });
}
