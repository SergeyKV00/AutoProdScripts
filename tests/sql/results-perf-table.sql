-- Постоянная тестовая таблица dbo.ApsResultsPerf с тяжёлыми данными.
-- Только для ТЕСТОВОЙ базы. Выполнять в SSMS: приложение не даёт создавать таблицы.
-- Повторный запуск удаляет и создаёт таблицу заново. Данные выдуманные.
-- Те же колонки, что в results-perf-temp.sql.

DECLARE @rows int = 5000;              -- 5000 строк при настройках ниже занимают около 0,5 ГБ
DECLARE @textChars int = 20000;
DECLARE @xmlItems int = 150;
DECLARE @hugeRows int = 3;
DECLARE @hugeChars int = 1000000;

DROP TABLE IF EXISTS dbo.ApsResultsPerf;

CREATE TABLE dbo.ApsResultsPerf
(
    Id          int            NOT NULL PRIMARY KEY,
    Code        nvarchar(20)   NOT NULL,
    Title       nvarchar(100)  NOT NULL,
    Amount      decimal(18, 2) NOT NULL,
    Created     datetime2(0)   NOT NULL,
    IsActive    bit            NOT NULL,
    Comment     nvarchar(200)  NULL,
    LongText    nvarchar(max)  NOT NULL,
    MultiLine   nvarchar(max)  NOT NULL,
    XmlData     xml            NOT NULL,
    JsonData    nvarchar(max)  NOT NULL,
    HugeValue   nvarchar(max)  NULL
);

WITH n AS
(
    SELECT TOP (@rows) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
    FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b
)
INSERT dbo.ApsResultsPerf WITH (TABLOCK)
SELECT
    i,
    CONCAT(N'R-', RIGHT(CONCAT(N'000000', i), 6)),
    CONCAT(N'Тестовая запись номер ', i),
    i * 17.35,
    DATEADD(minute, -i, SYSDATETIME()),
    i % 2,
    CASE WHEN i % 5 = 0 THEN NULL ELSE CONCAT(N'Комментарий к записи ', i) END,
    LEFT(REPLICATE(CAST(CONCAT(N'Строка ', i, N' содержит длинный текст без переносов; ') AS nvarchar(max)),
                   @textChars / 40 + 1), @textChars),
    REPLICATE(CAST(CONCAT(N'Запись ', i, N': очередная строка многострочного значения', CHAR(13), CHAR(10)) AS nvarchar(max)), 100),
    CAST(CONCAT(
        N'<document id="', i, N'">',
        REPLICATE(CAST(CONCAT(N'<item code="', i, N'" status="active"><name>Позиция</name><value>', i * 3, N'</value></item>') AS nvarchar(max)),
                  @xmlItems),
        N'</document>') AS xml),
    CONCAT(
        N'{"id":', i, N',"items":[',
        REPLICATE(CAST(CONCAT(N'{"code":', i, N',"name":"Позиция"},') AS nvarchar(max)), 100),
        N'{}]}'),
    CASE WHEN i <= @hugeRows
         THEN LEFT(REPLICATE(CAST(N'0123456789 ' AS nvarchar(max)), @hugeChars / 11 + 1), @hugeChars)
    END
FROM n;

SELECT COUNT(*) AS [Строк] FROM dbo.ApsResultsPerf;

-- Запросы для проверки в приложении:
--   SELECT TOP (500) * FROM dbo.ApsResultsPerf ORDER BY Id;
--   SELECT TOP (5000) Id, Code, XmlData FROM dbo.ApsResultsPerf ORDER BY Id;
--   SELECT * FROM dbo.ApsResultsPerf WHERE Id <= 3;

-- Убрать за собой:
--   DROP TABLE dbo.ApsResultsPerf;
