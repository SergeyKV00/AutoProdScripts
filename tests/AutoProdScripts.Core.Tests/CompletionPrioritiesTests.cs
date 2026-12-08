using AutoProdScripts.Core.Completion;

namespace AutoProdScripts.Core.Tests;

public sealed class CompletionPrioritiesTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "aps-priority-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private static SqlCompletionItem Item(string text, SqlCompletionKind kind = SqlCompletionKind.Table) => new(text, text, kind);

    private static string[] Filtered(CompletionPriorities marked, string typed, params SqlCompletionItem[] items) =>
        SqlCompletionMatcher.Filter(items, i => i, typed, marked).Select(i => i.Text).ToArray();

    [Fact]
    public void MarkSurvivesReloadAndTogglesOff()
    {
        new CompletionPriorities(_directory).Toggle(Item("Users"));
        var reloaded = new CompletionPriorities(_directory);
        // Таблица помнится без учёта регистра и в списке JOIN тоже.
        Assert.True(reloaded.Contains(SqlCompletionKind.Join, "users"));
        Assert.False(reloaded.Contains(SqlCompletionKind.Column, "Users"));

        reloaded.Toggle(Item("Users"));
        Assert.False(new CompletionPriorities(_directory).Contains(Item("Users")));
    }

    [Fact]
    public void BrokenFileMeansNoMarks()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "completion-priority.json"), "{");
        Assert.False(new CompletionPriorities(_directory).Contains(Item("Users")));
    }

    [Fact]
    public void MarkedGoFirstButNotAboveTheWholeWord()
    {
        var marked = new CompletionPriorities(_directory);
        marked.Toggle(Item("UserSettings"));

        Assert.Equal(["UserSettings", "Orders", "Users"],
            Filtered(marked, "", Item("Orders"), Item("Users"), Item("UserSettings")));
        Assert.Equal(["UserSettings", "Users"], Filtered(marked, "Use", Item("Users"), Item("UserSettings")));
        Assert.Equal(["User", "UserSettings"], Filtered(marked, "User", Item("UserSettings"), Item("User")));
    }
}
