-- Тяжёлые результаты для проверки отображения.
-- Только временная таблица: выполняется прямо в «Запросах», в режиме «только чтение», на любой базе.
-- Всё одним пакетом, без GO. Данные выдуманные.

DECLARE @rows int = 500;               -- сколько строк (до 10000 — лимит строк приложения)
DECLARE @textChars int = 20000;        -- длина длинного текста в каждой строке
DECLARE @xmlItems int = 150;           -- элементов в XML каждой строки (около 100 знаков на элемент)
DECLARE @hugeRows int = 3;             -- строк с одним очень большим значением
DECLARE @hugeChars int = 1000000;      -- его длина

CREATE TABLE #perf
(
    Id          int            NOT NULL PRIMARY KEY,
    Code        nvarchar(20)   NOT NULL,
    Title       nvarchar(100)  NOT NULL,
    Amount      decimal(18, 2) NOT NULL,
    Created     datetime2(0)   NOT NULL,
    IsActive    bit            NOT NULL,
    Comment     nvarchar(200)  NULL,
    LongText    nvarchar(max)  NOT NULL,   -- одна очень длинная строка без переносов
    MultiLine   nvarchar(max)  NOT NULL,   -- много строк внутри ячейки
    XmlData     xml            NOT NULL,
    JsonData    nvarchar(max)  NOT NULL,
    HugeValue   nvarchar(max)  NULL
);

WITH n AS
(
    SELECT TOP (@rows) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
    FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b
)
INSERT #perf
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

-- Всё вместе: широкая таблица с тяжёлыми ячейками.
SELECT * FROM #perf ORDER BY Id;

-- Только короткие колонки: для сравнения, тормозит ли без длинных значений.
SELECT Id, Code, Title, Amount, Created, IsActive, Comment FROM #perf ORDER BY Id;

-- Сколько это в знаках.
SELECT
    COUNT(*) AS [Строк],
    SUM(DATALENGTH(LongText) + DATALENGTH(MultiLine) + DATALENGTH(JsonData) + ISNULL(DATALENGTH(HugeValue), 0)
        + DATALENGTH(XmlData)) / 1024 / 1024 AS [Мегабайт в длинных колонках]
FROM #perf;
