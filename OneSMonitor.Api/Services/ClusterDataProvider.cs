using OneSMonitor.Core.Models;
using OneSMonitor.Core.Services;
using OneSMonitor.Core.Helpers;
using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;

namespace OneSMonitor.Api.Services;

public class ClusterDataProvider(
    ILogger<ClusterDataProvider> logger,
    IRacService racService,
    IInfobaseCacheManager ibCache,
    IMemoryCache cache) : IClusterDataProvider
{
    private readonly ConcurrentDictionary<string, string> _passwordCache = new();
    private readonly ConcurrentDictionary<string, (int PatternIdx, string AuthMode, bool ForceQuotes)> _racConfigCache = new();
    private readonly SemaphoreSlim _ibInfoSemaphore = new(3);

    public async Task<string> RunSmartRacAsync(ClusterInfo cluster, string racPath, string mode, string action, string? clusterId = null)
    {
        var admin = cluster.ClusterUser;
        var pwd = cluster.ClusterPassword;
        var ras = cluster.RasAddress;

        var decryptedPwd = "";
        if (!string.IsNullOrEmpty(pwd))
        {
            decryptedPwd = _passwordCache.GetOrAdd(pwd, encrypted => EncryptionHelper.Decrypt(encrypted));
        }

        var patterns = new List<Func<string, string, string, string, string, string>>
        {
            (r, m, a, c, u) => $"{r} {m} {a} {c} {u}",
            (r, m, a, c, u) => $"{r} {m} {a} {c.Replace("=", " ")} {u.Replace("=", " ")}",
            (r, m, a, c, u) => $"{m} {a} {r} {c} {u}",
            (r, m, a, c, u) => $"{m} {a} {r} {c.Replace("=", " ")} {u.Replace("=", " ")}",
            (r, m, a, c, u) => $"{r} {m} {c} {u} {a}"
        };

        string cidPart = clusterId != null ? $"--cluster={racService.EscapeRacParam(clusterId)}" : "";

        if (_racConfigCache.TryGetValue(ras, out var cachedCfg))
        {
            var cachedRes = await TryWithPattern(cachedCfg.PatternIdx, cachedCfg.AuthMode, cachedCfg.ForceQuotes, false);
            if (cachedRes != null) return cachedRes;
            _racConfigCache.TryRemove(ras, out _);
        }

        var authModes = new List<string> { "Anon", "Auth", "InfobaseOnly", "ClusterOnly" };
        int? prefIdx = racService.GetPreferredPattern(ras);
        
        if (prefIdx.HasValue && prefIdx.Value < patterns.Count)
        {
            var resAnon = await TryWithPattern(prefIdx.Value, "Anon", false);
            if (resAnon != null) return resAnon;

            if (!string.IsNullOrEmpty(admin))
            {
                foreach (var authMode in new[] { "Auth", "InfobaseOnly", "ClusterOnly" })
                {
                    var res = await TryWithPattern(prefIdx.Value, authMode, false);
                    if (res != null) return res;
                }
            }
        }

        for (int i = 0; i < patterns.Count; i++)
        {
            if (prefIdx.HasValue && i == prefIdx.Value) continue;

            var resAnon = await TryWithPattern(i, "Anon", null, true);
            if (resAnon != null) return resAnon;

            if (!string.IsNullOrEmpty(admin))
            {
                foreach (var authMode in new[] { "Auth", "InfobaseOnly", "ClusterOnly" })
                {
                    var res = await TryWithPattern(i, authMode, null, true);
                    if (res != null) return res;
                }
            }
        }
        return "";

        async Task<string?> TryWithPattern(int patternIdx, string authMode, bool? specificQuotes = null, bool updatePreferred = true)
        {
            var quoteOptions = specificQuotes.HasValue ? new[] { specificQuotes.Value } : new[] { false, true };
            foreach (var forceQuotes in quoteOptions)
            {
                string uParam = admin ?? "";
                string pParam = decryptedPwd;
                if (forceQuotes) { uParam = $"\"{uParam.Replace("\"", "\\\"")}\""; pParam = $"\"{pParam.Replace("\"", "\\\"")}\""; }
                else { uParam = racService.EscapeRacParam(uParam); pParam = racService.EscapeRacParam(pParam); }

                string authPart = "";
                if (authMode == "ClusterOnly")
                {
                    authPart = $"--cluster-user={uParam} --cluster-pwd={pParam}";
                }
                else if (authMode == "InfobaseOnly")
                {
                    if (mode is "infobase" or "scheduled-job" or "session" or "lock")
                        authPart = $"--infobase-user={uParam} --infobase-pwd={pParam}";
                    else continue;
                }
                else if (authMode == "Auth")
                {
                    authPart = $"--cluster-user={uParam} --cluster-pwd={pParam}";
                    if (mode is "infobase" or "scheduled-job" or "session" or "lock")
                        authPart += $" --infobase-user={uParam} --infobase-pwd={pParam}";
                }

                var args = patterns[patternIdx](ras, mode, action, cidPart, authPart);
                try
                {
                    var res = await racService.RunRacAsync(racPath, args, logErrors: false);
                    if (res.ExitCode == 0)
                    {
                        if (updatePreferred) 
                            racService.SetPreferredPattern(ras, patternIdx);
                        
                        _racConfigCache[ras] = (patternIdx, authMode, forceQuotes);
                        return res.Output;
                    }

                    bool isNetworkError = string.Equals(res.Error, "Timeout", StringComparison.OrdinalIgnoreCase) ||
                        res.Error.Contains("Требуемый адрес", StringComparison.OrdinalIgnoreCase) || 
                        res.Error.Contains("context", StringComparison.OrdinalIgnoreCase) ||
                        res.Error.Contains("подключение", StringComparison.OrdinalIgnoreCase) ||
                        res.Error.Contains("socket", StringComparison.OrdinalIgnoreCase) ||
                        res.Error.Contains("10061", StringComparison.OrdinalIgnoreCase) ||
                        res.Error.Contains("10060", StringComparison.OrdinalIgnoreCase) ||
                        res.Error.Contains("timeout", StringComparison.OrdinalIgnoreCase) ||
                        res.Error.Contains("connection", StringComparison.OrdinalIgnoreCase) ||
                        res.Error.Contains("refused", StringComparison.OrdinalIgnoreCase) ||
                        res.Error.Contains("хост", StringComparison.OrdinalIgnoreCase) ||
                        res.Error.Contains("узел", StringComparison.OrdinalIgnoreCase);

                    if (isNetworkError) 
                        return "";
                    
                    return null;
                }
                catch (Exception ex) { logger.LogDebug(ex, "RunRac pattern {p} failed", patternIdx); }
            }
            return null;
        }
    }

    public async Task<ClusterDataResult> GetClusterDataAsync(ClusterInfo cluster, string racPath, CancellationToken ct)
    {
        var allDbResults = new List<InfoBaseStatus>();
        var allProcesses = new List<WorkerProcessInfo>();
        var allSessions = new List<SessionDetail>();
        var allLocks = new List<LockInfo>();

        var ras = cluster.RasAddress;

        var clusterCacheKey = $"cluster_list_{ras}";
        if (!cache.TryGetValue(clusterCacheKey, out string? clusterList))
        {
            clusterList = await RunSmartRacAsync(cluster, racPath, "cluster", "list");
            if (!string.IsNullOrWhiteSpace(clusterList))
                cache.Set(clusterCacheKey, clusterList, TimeSpan.FromMinutes(10));
            else
                cache.Set(clusterCacheKey, "", TimeSpan.FromMinutes(2));
        }

        if (string.IsNullOrWhiteSpace(clusterList)) 
        {
            return new ClusterDataResult(allDbResults, allProcesses, allSessions, allLocks, false, "RAC connection failed or timeout");
        }

        var clustersDetailed = RacParser.ParseClusters(clusterList);
        foreach (var (cid, clusterName) in clustersDetailed)
        {
            if (ct.IsCancellationRequested) break;

            var tIbList = RunSmartRacAsync(cluster, racPath, "infobase", "summary list", cid);
            var tSessions = RunSmartRacAsync(cluster, racPath, "session", "list", cid);
            var tConnections = RunSmartRacAsync(cluster, racPath, "connection", "list", cid);
            var tProcesses = RunSmartRacAsync(cluster, racPath, "process", "list", cid);
            var tLocks = RunSmartRacAsync(cluster, racPath, "lock", "list", cid);

            await Task.WhenAll(tIbList, tSessions, tConnections, tProcesses, tLocks);

            var ibCacheKey = $"ib_list_{ras}_{cid}";
            if (!cache.TryGetValue(ibCacheKey, out string? ibList))
            {
                ibList = await tIbList;
                if (!string.IsNullOrEmpty(ibList))
                    cache.Set(ibCacheKey, ibList, TimeSpan.FromMinutes(10));
            }

            var infoBasesDetailed = RacParser.ParseInfoBasesDetailed(ibList ?? "", cluster.HostName, cluster.Environment, clusterName);
            var infoBases = RacParser.ParseInfoBases(ibList ?? "");

            var ibIdToName = infoBases.ToDictionary(ib => ib.Id, ib => ib.Name, StringComparer.OrdinalIgnoreCase);
            var ibNameToId = infoBases.ToDictionary(ib => ib.Name, ib => ib.Id, StringComparer.OrdinalIgnoreCase);

            var connectionOutput = await tConnections;
            var connectionPids = RacParser.ParseConnectionPids(connectionOutput);
            var connectionCounts = RacParser.ParseConnectionCounts(connectionOutput);

            var sessionOutput = await tSessions;
            var sessionCounts = RacParser.ParseSessionCounts(sessionOutput);
            var sessionDetails = RacParser.ParseSessionDetails(sessionOutput, ibIdToName, cluster.HostName, cluster.Environment, clusterName, connectionPids);
            allSessions.AddRange(sessionDetails);

            allProcesses.AddRange(RacParser.ParseProcesses(await tProcesses, cluster.HostName, cluster.Environment, clusterName));
            allLocks.AddRange(RacParser.ParseLocks(await tLocks, ibIdToName, cluster.HostName, cluster.Environment));

            var sessionsByInfoBase = sessionDetails.GroupBy(s => s.InfoBaseId).ToDictionary(g => g.Key, g => g.ToList());
            var dbNamesToProcess = infoBases.Select(ib => ib.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var dbTasks = dbNamesToProcess.Select(async dbName =>
            {
                var ibId = ibNameToId.GetValueOrDefault(dbName);
                if (ibId == null) return;

                var db = infoBasesDetailed.FirstOrDefault(d => d.Name.Equals(dbName, StringComparison.OrdinalIgnoreCase));
                if (db == null) return;

                db.InfoBaseId = ibId;
                db.SessionCount = sessionCounts.GetValueOrDefault(ibId, 0);
                db.ConnectionCount = connectionCounts.GetValueOrDefault(ibId, 0);

                if (ibCache.TryGet(ibId, out var cached) && (DateTime.UtcNow - cached.Timestamp).TotalMinutes < 60)
                {
                    db.SessionsDeny = cached.SessionsDeny;
                    db.ScheduledJobsDeny = cached.JobsDeny;
                }
                else
                {
                    await _ibInfoSemaphore.WaitAsync();
                    try
                    {
                        string ibInfo = await RunSmartRacAsync(cluster, racPath, "infobase", "info --infobase=" + ibId, cid);
                        db.SessionsDeny = RacParser.ParseKeyValue(ibInfo, "sessions-deny", "off");
                        db.ScheduledJobsDeny = RacParser.ParseKeyValue(ibInfo, "scheduled-jobs-deny", "off");
                        ibCache.Update(ibId, db.SessionsDeny, db.ScheduledJobsDeny);
                    }
                    finally { _ibInfoSemaphore.Release(); }
                }

                var dbSessions = sessionsByInfoBase.GetValueOrDefault(ibId) ?? new List<SessionDetail>();
                db.HeavySessionsCount = dbSessions.Count(s => s.MemoryCurrent > 2_147_483_648L);
                db.IdleSessionsCount = dbSessions.Count(s => DateTime.TryParse(s.LastActiveAt, out var last) && (DateTime.UtcNow - last.ToUniversalTime()).TotalHours > 2);

                lock (allDbResults) { allDbResults.Add(db); }
            });

            await Task.WhenAll(dbTasks);
        }

        return new ClusterDataResult(allDbResults, allProcesses, allSessions, allLocks, true, null);
    }
}
