namespace AutoProdScripts.Core.Ai;

/// <summary>
/// Словари имён колонок и таблиц: русский, казахский, английский, транслит. Правятся только здесь.
/// Запись — слова через пробел: «last name» найдёт LastName, last_name и lastname. «*» — любое окончание слова.
/// </summary>
internal static class ColumnNameDictionary
{
    internal sealed record Entry(string Rule, PersonalKind Kind, params string[] Phrases);

    /// <summary>Чувствительные колонки: скрываются целиком.</summary>
    public static readonly Entry[] Sensitive =
    [
        new("diagnosis", PersonalKind.None,
            "diagnos*", "disease*", "illness*", "icd", "icd10", "mkb", "mkb10", "диагноз*", "болезн*", "заболеван*", "мкб", "мкб10",
            "diagnoz*", "bolezn*", "zabolevan*", "ауру*", "сырқат*"),
        new("health", PersonalKind.None,
            "health*", "anamnes*", "allerg*", "treatment*", "pregnan*", "disabilit*", "hiv", "blood group", "blood type", "symptom*",
            "здоров*", "анамнез*", "аллерг*", "лечен*", "беременн*", "инвалид*", "вич", "группа крови", "симптом*", "жалобы",
            "zdorov*", "lechen*", "beremenn*", "invalid", "invalidnost*", "gruppa krovi", "денсаулық*", "жүктілік*", "мүгедек*", "қан тобы"),
        new("password", PersonalKind.None,
            "password*", "passwd", "passw", "pwd", "pass hash", "pin", "pin code", "парол*", "пин", "пин код", "parol", "құпиясөз*", "құпия сөз"),
        new("token", PersonalKind.None,
            "token*", "secret*", "api key", "access key", "private key", "credential*", "otp", "salt", "токен*", "секрет*", "ключ доступа"),
        new("finance", PersonalKind.None,
            "salary", "salaries", "wage*", "income*", "payroll*", "balance*", "iban", "bank account*", "account number", "account no",
            "card number", "card no", "credit card*", "cvv", "cvc", "credit*", "loan*", "debt*",
            "зарплат*", "оклад*", "доход*", "баланс*", "номер счета", "расчетный счет", "номер карты", "кредит*", "задолженност*", "долг*",
            "zarplat*", "oklad*", "dohod*", "schet", "kredit*", "dolg*", "жалақы*", "табыс*", "несие*", "қарыз*")
    ];

    /// <summary>Личные колонки.</summary>
    public static readonly Entry[] Personal =
    [
        new("email", PersonalKind.Email, "email*", "e mail", "mail", "почта", "эл почта", "электронная почта", "имейл", "pochta", "пошта*"),
        new("iin", PersonalKind.Iin, "iin", "inn", "individual identification number", "иин", "инн", "жсн", "zhsn", "jsn"),
        new("phone", PersonalKind.Phone,
            "phone*", "telephone*", "tel", "mobile*", "msisdn", "whatsapp", "fax", "телефон*", "тел", "мобильн*", "сотов*", "факс",
            "telefon*", "mobiln*", "sotov*", "ұялы*"),
        new("last_name", PersonalKind.Other,
            "last name", "surname*", "family name", "maiden name", "фамили*", "famili*", "familiya", "тегі", "tegi"),
        new("first_name", PersonalKind.Other,
            "first name", "given name", "fname", "lname", "mname", "nickname", "nick name", "имя", "imya", "есімі"),
        new("middle_name", PersonalKind.Other,
            "middle name", "patronymic*", "second name", "отчеств*", "otchestv*", "әкесінің аты", "akesinin aty"),
        new("full_name", PersonalKind.Person,
            "full name", "fio", "person name", "patient name", "customer name", "client name", "employee name", "doctor name", "contact name",
            "display name", "фио", "ф и о", "полное имя", "имя пациента", "имя клиента", "пациент фио", "polnoe imya",
            "аты жөні", "толық аты", "тегі аты", "aty zhoni", "tolyk aty"),
        new("birth_date", PersonalKind.Other,
            "birth*", "dob", "date of birth", "born", "рожден*", "rozhden*", "rojden*", "туған күн*", "туылған*", "tugan kun*"),
        new("address", PersonalKind.Other,
            "address*", "addr", "street*", "house number", "apartment*", "zip code", "postal code", "адрес*", "улица", "квартир*", "индекс почтовый",
            "место жительства", "adres*", "ulica", "ulitsa", "kvartir*", "мекенжай*", "мекен жай*", "көше*", "пәтер*"),
        new("document", PersonalKind.Other,
            "passport*", "document number", "document no", "doc number", "doc no", "id card*", "identity card*", "driver license*", "ssn", "snils",
            "паспорт*", "номер документа", "удостоверен*", "снилс", "полис*", "pasport*", "nomer dokumenta", "udostoveren*",
            "жеке куәлік*", "куәлік*", "төлқұжат*"),
        new("login", PersonalKind.Other, "login*", "user name", "логин*", "имя пользователя", "ip address", "ip адрес")
    ];

    /// <summary>Просто «имя»: чьё оно, решает таблица.</summary>
    public static readonly string[] GenericNames = ["name", "names", "nm", "имя", "imya", "наименование", "аты", "aty", "атауы"];

    /// <summary>Таблицы о людях: Name в них — ФИО.</summary>
    public static readonly string[] PersonTables =
    [
        "patient*", "customer*", "client*", "person", "persons", "people", "user", "users", "employee*", "staff", "doctor*", "citizen*",
        "contact*", "member*", "student*", "relative*", "visitor*",
        "пациент*", "клиент*", "сотрудник*", "работник*", "врач*", "пользовател*", "граждан*", "физлиц*", "люди", "человек", "контакт*", "родственник*",
        "pacient*", "klient*", "sotrudnik*", "rabotnik*", "vrach*", "fizlic*", "grazhdan*",
        "науқас*", "қызметкер*", "дәрігер*", "азамат*", "пайдаланушы*", "адам*"
    ];

    /// <summary>Справочники: слово рядом с человеком (PatientStatus) делает таблицу справочником.</summary>
    public static readonly string[] ReferenceTables =
    [
        "drug*", "medicine*", "medication*", "product*", "goods", "item*", "type*", "kind*", "status*", "categor*", "ref", "dict*", "lookup*",
        "catalog*", "country", "countries", "city", "cities", "region*", "role*", "department*", "position*", "group*", "setting*",
        "справочник*", "спр", "препарат*", "лекарств*", "товар*", "тип", "типы", "вид", "виды", "статус*", "категори*", "город*", "регион*",
        "роль", "роли", "отдел*", "должност*", "групп*", "настройк*",
        "spravochnik*", "spr", "preparat*", "lekarstv*", "tovar*", "анықтамалық*", "дәрі", "дәрілер", "тауар*", "қала*"
    ];
}
