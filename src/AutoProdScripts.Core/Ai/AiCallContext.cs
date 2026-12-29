namespace AutoProdScripts.Core.Ai;

public enum AiCallSource
{
    Chat,
    Mcp
}

/// <summary>Кто вызывает инструмент. Создаёт приложение; в параметры модели не входит.</summary>
public sealed record AiCallContext(AiCallSource Source, Guid SessionId)
{
    /// <summary>Имя приложения, под которым вызов виден на SQL Server.</summary>
    public string ApplicationName => Source switch
    {
        AiCallSource.Chat => "AutoProdScripts AI Chat",
        AiCallSource.Mcp => "AutoProdScripts MCP",
        _ => throw new InvalidOperationException("Неизвестный источник вызова.")
    };
}
