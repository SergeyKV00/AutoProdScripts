-- Учебная база для проверки доступа ИИ. Все люди и значения выдуманы.
-- Выполнять на LocalDB: (localdb)\MSSQLLocalDB
IF DB_ID(N'AiDemo') IS NULL
    CREATE DATABASE AiDemo;
GO
USE AiDemo;
GO
IF OBJECT_ID(N'dbo.Visit') IS NULL
BEGIN
    CREATE TABLE dbo.Patient
    (
        Id int NOT NULL PRIMARY KEY,
        FullName nvarchar(150) NULL,
        Iin varchar(12) NULL,
        Phone varchar(30) NULL,
        City nvarchar(50) NULL
    );
    CREATE TABLE dbo.Visit
    (
        Id int NOT NULL PRIMARY KEY,
        PatientId int NOT NULL REFERENCES dbo.Patient (Id),
        Department nvarchar(50) NOT NULL,
        Price decimal(10, 2) NOT NULL
    );
    INSERT dbo.Patient (Id, FullName, Iin, Phone, City) VALUES
        (1, N'Выдуманов Тест Примерович', '000000000001', '+7 700 000 00 01', N'Север'),
        (2, N'Образцова Проба Макетовна', '000000000002', '+7 700 000 00 02', N'Юг'),
        (3, N'Шаблонов Пример Тестович', '000000000003', '+7 700 000 00 03', N'Север');
    INSERT dbo.Visit (Id, PatientId, Department, Price) VALUES
        (1, 1, N'Терапия', 1000), (2, 1, N'Хирургия', 2500), (3, 2, N'Терапия', 1200), (4, 3, N'Лаборатория', 700);
END
