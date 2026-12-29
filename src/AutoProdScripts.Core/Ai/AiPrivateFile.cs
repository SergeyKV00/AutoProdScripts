using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace AutoProdScripts.Core.Ai;

/// <summary>Файлы, доступные только текущему пользователю и системе; права папки не наследуются.</summary>
[SupportedOSPlatform("windows")]
internal static class AiPrivateFile
{
    /// <summary>Создать пустой файл или, если он уже есть, ограничить его права.</summary>
    public static void Create(string path)
    {
        try
        {
            CreateNew(path).Dispose();
        }
        catch (IOException) when (File.Exists(path))
        {
            Restrict(path);
        }
    }

    /// <summary>Права задаются при создании, а не после: файл ни мгновения не доступен другим.</summary>
    public static FileStream CreateNew(string path) =>
        new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.ReadWrite | FileShare.Delete,
            4096, FileOptions.None, OwnerOnly());

    public static void Restrict(string path) => new FileInfo(path).SetAccessControl(OwnerOnly());

    private static FileSecurity OwnerOnly()
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        using var identity = WindowsIdentity.GetCurrent();
        foreach (var sid in new[] { identity.User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }
}
