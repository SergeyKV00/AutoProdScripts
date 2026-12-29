using AutoProdScripts.McpServer;

// Аргументов и переменных настройки нет намеренно: клиент не должен выбирать, откуда читать политику и подключения.
return await McpApp.RunAsync(McpSettings.ForCurrentUser);
