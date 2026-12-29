using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using AutoProdScripts.Core.Connections;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace AutoProdScripts.McpServer;

/// <param name="DataDirectory">Папка с connections.json и ai-policy.json.</param>
/// <param name="LocalDirectory">Папка с историей и ключом псевдонимов.</param>
/// <param name="ConfirmExe">Приложение, которое показывает окно подтверждения.</param>
internal sealed record McpSettings(string DataDirectory, string LocalDirectory, string ConfirmExe, ISecretStore Secrets)
{
    public static McpSettings ForCurrentUser() => new(
        Path.Combine(UserFolder("AppData"), "AutoProdScripts"),
        Path.Combine(UserFolder("Local AppData"), "AutoProdScripts"),
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "AutoProdScripts.exe")),
        new CredentialSecretStore());

    /// <summary>
    /// Папка профиля без участия переменных окружения. Их задаёт клиент MCP, а Environment.GetFolderPath им верит:
    /// через APPDATA или USERPROFILE серверу подсунули бы чужую политику.
    /// </summary>
    private static string UserFolder(string name)
    {
        const string profileVariable = "%USERPROFILE%";
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
        var path = key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? string.Empty;
        if (path.StartsWith(profileVariable, StringComparison.OrdinalIgnoreCase))
            path = ProfileDirectory() + path[profileVariable.Length..];
        return Path.IsPathFullyQualified(path) && !path.Contains('%')
            ? path
            : throw new InvalidOperationException("Не удалось определить папку данных пользователя.");
    }

    private static string ProfileDirectory()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var size = 1024;
        var path = new StringBuilder(size);
        return GetUserProfileDirectory(identity.AccessToken, path, ref size)
            ? path.ToString()
            : throw new InvalidOperationException("Не удалось определить папку профиля.");
    }

    [DllImport("userenv.dll", EntryPoint = "GetUserProfileDirectoryW", CharSet = CharSet.Unicode)]
    private static extern bool GetUserProfileDirectory(SafeAccessTokenHandle token, StringBuilder path, ref int size);
}
