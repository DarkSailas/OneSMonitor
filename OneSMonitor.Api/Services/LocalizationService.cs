using System.Globalization;
using System.Resources;

namespace OneSMonitor.Api.Services;

/// <summary>
/// Сервис локализации UI-строк.
/// Позволяет получать локализованные строки по ключу и текущей культуре.
/// </summary>
public interface ILocalizationService
{
    /// <summary>Получить локализованную строку по ключу.</summary>
    string GetString(string key);

    /// <summary>Получить локализованную строку с форматированием.</summary>
    string GetString(string key, params object[] args);

    /// <summary>Установить культуру (например, "ru-RU" или "en-US").</summary>
    void SetCulture(string cultureName);

    /// <summary>Получить текущую культуру.</summary>
    CultureInfo CurrentCulture { get; }
}

/// <summary>
/// Реализация локализации через ResourceManager.
/// </summary>
public class LocalizationService : ILocalizationService
{
    private readonly ResourceManager _resourceManager;
    private CultureInfo _currentCulture;

    public LocalizationService()
    {
        _resourceManager = new ResourceManager("OneSMonitor.Api.Resources.UIStrings",
            typeof(LocalizationService).Assembly);
        _currentCulture = new CultureInfo("ru-RU");
    }

    public CultureInfo CurrentCulture => _currentCulture;

    public string GetString(string key)
    {
        var value = _resourceManager.GetString(key, _currentCulture);
        return value ?? key;
    }

    public string GetString(string key, params object[] args)
    {
        var value = _resourceManager.GetString(key, _currentCulture);
        if (value == null) return key;
        try
        {
            return string.Format(value, args);
        }
        catch (FormatException)
        {
            return value;
        }
    }

    public void SetCulture(string cultureName)
    {
        try
        {
            _currentCulture = new CultureInfo(cultureName);
        }
        catch (CultureNotFoundException)
        {
            _currentCulture = new CultureInfo("en-US");
        }
    }
}