using System.IO;
using AutoProdScripts.Core.Connections;

namespace AutoProdScripts.Services;

/// <summary>Где приложение хранит данные. Другого места для пользователя нет: аргументов и переменных окружения намеренно нет.</summary>
internal static class AppPaths
{
    /// <summary>%AppData%\AutoProdScripts.</summary>
    public static string Data { get; private set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AutoProdScripts");

    /// <summary>%LocalAppData%\AutoProdScripts: история и ключ псевдонимов.</summary>
    public static string Local { get; private set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoProdScripts");

    /// <summary>Пароли и ключи — Credential Manager.</summary>
    public static ISecretStore Secrets { get; private set; } = new CredentialSecretStore();

    /// <summary>Данные подменены тестом: главное окно само не открывается.</summary>
    internal static bool IsRedirected { get; private set; }

    /// <summary>Только для тестов и только до первого обращения к <see cref="App"/>: настоящие данные пользователя не трогаются.</summary>
    internal static void Redirect(string directory, ISecretStore secrets)
    {
        Data = Path.Combine(directory, "Roaming");
        Local = Path.Combine(directory, "Local");
        Secrets = secrets;
        IsRedirected = true;
    }
}
