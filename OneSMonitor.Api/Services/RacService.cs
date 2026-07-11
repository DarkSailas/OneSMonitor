using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace OneSMonitor.Api.Services
{
    public class RacService(ILogger<RacService> logger) : IRacService
    {
        private readonly ILogger<RacService> _logger = logger;
        private static readonly ActivitySource _activitySource = new("OneSMonitor.RacService");
        // Ограничение глобальной конкурентности RAC для предотвращения перегрузки сервера
        private readonly SemaphoreSlim _racSemaphore = new(24);

        // Кэш предпочтительных паттернов для каждого RAS адреса (хост:порт -> индекс паттерна)
        private readonly ConcurrentDictionary<string, int> _preferredPatterns = new();

        private static readonly System.Buffers.SearchValues<char> NeedsQuotesSearchValues = 
            System.Buffers.SearchValues.Create(" &|><^=!%()");

        // Кастомные метрики OpenTelemetry (A-6)
        private static readonly Meter _meter = new("OneSMonitor.RacService", "1.0.0");
        private static readonly Counter<long> _racCallsTotal = _meter.CreateCounter<long>(
            "rac.calls.total", description: "Total number of rac.exe calls");
        private static readonly Counter<long> _racErrorsTotal = _meter.CreateCounter<long>(
            "rac.errors.total", description: "Total number of rac.exe errors");
        private static readonly Counter<long> _racTimeoutsTotal = _meter.CreateCounter<long>(
            "rac.timeouts.total", description: "Total number of rac.exe timeouts");
        private static readonly Histogram<double> _racDurationMs = _meter.CreateHistogram<double>(
            "rac.duration.ms", unit: "ms", description: "Duration of rac.exe calls");
        private static readonly Counter<long> _racRetriesTotal = _meter.CreateCounter<long>(
            "rac.retries.total", description: "Total number of rac.exe retries");

        public int? GetPreferredPattern(string rasAddress)
        {
            if (_preferredPatterns.TryGetValue(rasAddress, out int index)) return index;
            return null;
        }

        public void SetPreferredPattern(string rasAddress, int index)
        {
            _preferredPatterns[rasAddress] = index;
        }

        public async Task<RacResult> RunRacAsync(string racPath, string args, int timeoutSeconds = 60, bool logErrors = true)
        {
            using var activity = _activitySource.StartActivity("RunRac");
            activity?.SetTag("rac.args", args);

            var sw = Stopwatch.StartNew();
            _racCallsTotal.Add(1);

            const int maxRetries = 2; // I-5: Retry-логика для RAC
            int attempt = 0;

            while (true)
            {
                attempt++;
                await _racSemaphore.WaitAsync();
                try
                {
                    using var proc = new Process
                    {
                        StartInfo = new ProcessStartInfo
                        {
                            FileName = racPath,
                            Arguments = args,
                            UseShellExecute = false,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            CreateNoWindow = true
                        }
                    };

                    proc.Start();

                    var outputTask = proc.StandardOutput.ReadToEndAsync();
                    var errorTask = proc.StandardError.ReadToEndAsync();

                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
                    try
                    {
                        await proc.WaitForExitAsync(cts.Token);

                        var output = await outputTask;
                        var error = await errorTask;

                        bool isParameterError = error.Contains("Ошибка разбора параметра");
                        if (!string.IsNullOrWhiteSpace(error) && !isParameterError && logErrors)
                        {
                           _logger.LogWarning("rac.exe stderr: {err} (args: {args})", error.Trim(), args);
                        }

                        sw.Stop();
                        _racDurationMs.Record(sw.ElapsedMilliseconds);

                        return new RacResult(output, error, proc.ExitCode);
                    }
                    catch (OperationCanceledException)
                    {
                        sw.Stop();
                        _racTimeoutsTotal.Add(1);
                        _racDurationMs.Record(sw.ElapsedMilliseconds);

                        try { proc.Kill(entireProcessTree: true); } catch { }
                        if (logErrors)
                            _logger.LogWarning("Превышено время ожидания rac.exe ({sec}s): {args}", timeoutSeconds, args);

                        // I-5: Retry при таймауте
                        if (attempt <= maxRetries)
                        {
                            _racRetriesTotal.Add(1);
                            _logger.LogInformation("Retry rac.exe (attempt {a}/{m}): {args}", attempt, maxRetries, args);
                            continue;
                        }

                        return new RacResult("", "Timeout", -1);
                    }
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    _racErrorsTotal.Add(1);
                    _racDurationMs.Record(sw.ElapsedMilliseconds);

                    _logger.LogError(ex, "Ошибка выполнения rac.exe: {args}", args);

                    // I-5: Retry при исключении
                    if (attempt <= maxRetries)
                    {
                        _racRetriesTotal.Add(1);
                        _logger.LogInformation("Retry rac.exe after error (attempt {a}/{m}): {args}", attempt, maxRetries, args);
                        continue;
                    }

                    return new RacResult("", ex.Message, -1);
                }
                finally
                {
                    _racSemaphore.Release();
                }
            }
        }

        public string EscapeRacParam(string param)
        {
            if (string.IsNullOrEmpty(param)) return "\"\"";
            param = param.Trim();
            
            // Сверхбыстрый поиск спецсимволов через SearchValues (Оптимизация .NET 10)
            bool needsQuotes = param.AsSpan().ContainsAny(NeedsQuotesSearchValues);

            if (!needsQuotes)
                return param.Replace("\"", "\\\"");

            return $"\"{param.Replace("\"", "\\\"")}\"";
        }
    }
}
