namespace AutoProdScripts.Core.Connections;

/// <summary>Когда через подключение можно изменять данные.</summary>
public static class DataEditingPolicy
{
    /// <param name="enabled">Общий режим редактирования из настроек SQL.</param>
    public static bool Allows(bool enabled, DbConnectionProfile? profile) =>
        enabled && profile is { AllowDataChanges: true, ReadOnlyIntent: false };
}
