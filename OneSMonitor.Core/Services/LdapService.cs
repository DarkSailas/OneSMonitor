using System.DirectoryServices;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using OneSMonitor.Core.Models;
using OneSMonitor.Core.Helpers;
using System.Text;

namespace OneSMonitor.Core.Services;

public interface ILdapService
{
    Task<LdapAuthResult> ValidateUserAsync(string username, string password, List<string>? groupsToFilter = null);
}

public class LdapAuthResult
{
    public bool Success { get; set; }
    public List<string> Groups { get; set; } = new();
    public string? ErrorMessage { get; set; }
}

public class LdapService : ILdapService
{
    private readonly SecuritySettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<LdapService> _logger;

    public LdapService(IOptions<OneSMonitorConfig> config, IMemoryCache cache, ILogger<LdapService> logger)
    {
        _settings = config.Value.Security;
        _cache = cache;
        _logger = logger;
    }

    public async Task<LdapAuthResult> ValidateUserAsync(string username, string password, List<string>? groupsToFilter = null)
    {
        var result = new LdapAuthResult();
        
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            return result;

        await Task.Run(() =>
        {
            List<string> domainsToTry = new();
            string samName = username;

            if (username.Contains('\\'))
            {
                var parts = username.Split('\\');
                domainsToTry.Add(parts[0]);
                samName = parts[1];
            }
            else if (username.Contains('@'))
            {
                var parts = username.Split('@');
                domainsToTry.Add(parts[1]);
                samName = parts[0];
            }
            else
            {
                if (_settings.AllowedAdDomains is { Count: > 0 })
                    domainsToTry.AddRange(_settings.AllowedAdDomains);
                else
                    _logger.LogWarning("AD: AllowedAdDomains не настроен в конфигурации. Добавьте домены в Security:AllowedAdDomains.");
            }

            foreach (var domain in domainsToTry)
            {
                try
                {
                    // Шаг 1: Bind — проверка пароля через LDAP
                    using (var authEntry = new DirectoryEntry($"LDAP://{domain}", username, password, AuthenticationTypes.Secure))
                    {
                        _ = authEntry.NativeObject;
                        result.Success = true;
                    }

                    if (result.Success)
                    {
                        _logger.LogInformation("AD: Пароль подтвержден для {User} в {Domain}", username, domain);
                        
                        // Шаг 2: Извлечение только необходимых групп (из списка groupsToFilter)
                        var decryptedLdapPwd = EncryptionHelper.Decrypt(_settings.LdapPassword);
                        using (var searchEntry = new DirectoryEntry($"LDAP://{domain}", _settings.LdapUsername, decryptedLdapPwd, AuthenticationTypes.Secure))
                        {
                            using (var searcher = new DirectorySearcher(searchEntry))
                            {
                                var eSamName = EscapeLdapFilterValue(samName);
                                var eUsername = EscapeLdapFilterValue(username);
                                searcher.Filter = $"(|(samAccountName={eSamName})(userPrincipalName={eUsername}))";
                                searcher.PropertiesToLoad.Add("distinguishedName");
                                
                                var userRes = searcher.FindOne();
                                if (userRes != null)
                                {
                                    var userDn = userRes.Properties["distinguishedName"][0].ToString();
                                    _logger.LogInformation("AD: Найден DN пользователя: {DN}", userDn);
                                    
                                    if (groupsToFilter != null && groupsToFilter.Count > 0)
                                    {
                                        var foundGroups = new List<string>();
                                        foreach (var groupName in groupsToFilter.Distinct())
                                        {
                                            try
                                            {
                                                var eGroupName = EscapeLdapFilterValue(groupName);
                                                var eUserDn = EscapeLdapFilterValue(userDn!);
                                                
                                                using var groupSearcher = new DirectorySearcher(searchEntry);
                                                // Проверка через recursive match operator (более надёжно для вложенных групп)
                                                groupSearcher.Filter = $"(&(objectClass=group)(cn={eGroupName})(member:1.2.840.113556.1.4.1941:={eUserDn}))";
                                                groupSearcher.PropertiesToLoad.Add("cn");
                                                
                                                if (groupSearcher.FindOne() != null)
                                                {
                                                    foundGroups.Add(groupName);
                                                }
                                            }
                                            catch (Exception ex) 
                                            { 
                                                _logger.LogDebug("AD: Ошибка поиска группы {G}: {E}", groupName, ex.Message);
                                            }
                                        }
                                        result.Groups.AddRange(foundGroups);
                                        _logger.LogInformation("AD: Найдено групп из фильтра: {Count} ({Groups})", 
                                            foundGroups.Count, string.Join(", ", foundGroups));
                                    }
                                    else
                                    {
                                        // Fallback: извлечение групп через memberOf (если groupsToFilter не задан)
                                        searcher.PropertiesToLoad.Clear();
                                        searcher.PropertiesToLoad.Add("memberOf");
                                        var searchResult = searcher.FindOne();
                                        if (searchResult?.Properties.Contains("memberOf") == true)
                                        {
                                            foreach (var res in searchResult.Properties["memberOf"])
                                            {
                                                var parts = res?.ToString()?.Split(',');
                                                if (parts?.Length > 0 && parts[0].StartsWith("CN=", StringComparison.OrdinalIgnoreCase))
                                                    result.Groups.Add(parts[0].Substring(3));
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        break;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("AD Auth Error {Domain}: {Msg}", domain, ex.Message);
                    result.ErrorMessage = ex.Message;
                }
            }
        });

        return result;
    }

    private string EscapeLdapFilterValue(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            switch (c)
            {
                case '*': sb.Append("\\2a"); break;
                case '(': sb.Append("\\28"); break;
                case ')': sb.Append("\\29"); break;
                case '\\': sb.Append("\\5c"); break;
                case '\u0000': sb.Append("\\00"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }
}
