using System.Globalization;

namespace LanMirror.Core.Services;

/// <summary>Strings used on the generated web pages. The language follows the application language.</summary>
public static class WebText
{
    private static readonly Dictionary<string, Dictionary<string, string>> Texts = new()
    {
        ["en"] = new()
        {
            ["IndexOf"] = "Index of",
            ["Name"] = "Name",
            ["Modified"] = "Last modified",
            ["Size"] = "Size",
            ["Parent"] = "Parent directory",
            ["Empty"] = "This folder is empty.",
            ["Filter"] = "Filter…",
            ["Zip"] = "Download folder as ZIP",
            ["Items"] = "{0} folders, {1} files, {2}",
            ["NotFound"] = "Not found",
            ["NotFoundText"] = "The requested address {0} was not found on this server.",
            ["Forbidden"] = "Forbidden",
            ["ForbiddenText"] = "Directory listing is disabled on this server.",
            ["Unauthorized"] = "Authorization required",
            ["Home"] = "Home",
            ["Powered"] = "Served by LanMirror",
            ["AccessDenied"] = "Access from your address is not allowed on this server.",
            ["Upload"] = "Upload files",
            ["UploadSend"] = "Send",
            ["UploadDrop"] = "Drop files here to upload them to this folder",
            ["Uploading"] = "Uploading… {0}%",
            ["UploadLimit"] = "up to {0} per file",
            ["UploadFailed"] = "Upload failed",
            ["UploadTooLarge"] = "{0} is larger than {1}.",
            ["UploadNotHere"] = "Files cannot be uploaded to this folder.",
            ["UploadNoFiles"] = "The request contains no files.",
            ["UploadExists"] = "A file with this name already exists.",
            ["UploadBadName"] = "Invalid file name.",
            ["UploadBadRequest"] = "Malformed upload request.",
            ["UploadDiskFull"] = "Not enough disk space.",
            ["UploadDenied"] = "No permission to write to this folder.",
            ["UploadCrossSite"] = "Uploads from other sites are not allowed.",
        },
        ["ru"] = new()
        {
            ["IndexOf"] = "Содержимое",
            ["Name"] = "Имя",
            ["Modified"] = "Изменён",
            ["Size"] = "Размер",
            ["Parent"] = "Родительский каталог",
            ["Empty"] = "Эта папка пуста.",
            ["Filter"] = "Фильтр…",
            ["Zip"] = "Скачать папку в ZIP",
            ["Items"] = "Папок: {0}, файлов: {1}, {2}",
            ["NotFound"] = "Не найдено",
            ["NotFoundText"] = "Запрошенный адрес {0} не найден на этом сервере.",
            ["Forbidden"] = "Доступ запрещён",
            ["ForbiddenText"] = "Просмотр каталогов отключён на этом сервере.",
            ["Unauthorized"] = "Требуется авторизация",
            ["Home"] = "Главная",
            ["Powered"] = "Раздаётся через LanMirror",
            ["AccessDenied"] = "С вашего адреса доступ к этому серверу запрещён.",
            ["Upload"] = "Загрузить файлы",
            ["UploadSend"] = "Отправить",
            ["UploadDrop"] = "Отпустите файлы, чтобы загрузить их в эту папку",
            ["Uploading"] = "Загрузка… {0}%",
            ["UploadLimit"] = "до {0} на файл",
            ["UploadFailed"] = "Не удалось загрузить",
            ["UploadTooLarge"] = "{0} больше {1}.",
            ["UploadNotHere"] = "В эту папку нельзя загружать файлы.",
            ["UploadNoFiles"] = "В запросе нет файлов.",
            ["UploadExists"] = "Файл с таким именем уже есть.",
            ["UploadBadName"] = "Недопустимое имя файла.",
            ["UploadBadRequest"] = "Неверный запрос на загрузку.",
            ["UploadDiskFull"] = "Недостаточно места на диске.",
            ["UploadDenied"] = "Нет прав на запись в эту папку.",
            ["UploadCrossSite"] = "Загрузка с других сайтов запрещена.",
        },
    };

    private static volatile string _language = "en";

    public static string Language
    {
        get => _language;
        set => _language = value != null && Texts.ContainsKey(value) ? value : "en";
    }

    public static CultureInfo Culture => Language == "ru" ? CultureInfo.GetCultureInfo("ru-RU") : CultureInfo.InvariantCulture;

    public static string T(string key) =>
        Texts[Language].TryGetValue(key, out var s) ? s : Texts["en"].TryGetValue(key, out var e) ? e : key;

    public static string FormatSize(long bytes) => Format.Size(bytes, Language);
}

public static class Format
{
    private static readonly string[] UnitsEn = ["B", "KB", "MB", "GB", "TB", "PB"];
    private static readonly string[] UnitsRu = ["Б", "КБ", "МБ", "ГБ", "ТБ", "ПБ"];

    public static string Size(long bytes, string language = "en")
    {
        var units = language == "ru" ? UnitsRu : UnitsEn;
        var culture = language == "ru" ? CultureInfo.GetCultureInfo("ru-RU") : CultureInfo.InvariantCulture;
        if (bytes < 1024) return $"{bytes} {units[0]}";
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1)
        {
            v /= 1024;
            i++;
        }
        return v.ToString(v >= 100 ? "0" : v >= 10 ? "0.0" : "0.00", culture) + " " + units[i];
    }

    public static string Speed(double bytesPerSecond, string language = "en") =>
        Size((long)bytesPerSecond, language) + (language == "ru" ? "/с" : "/s");
}
