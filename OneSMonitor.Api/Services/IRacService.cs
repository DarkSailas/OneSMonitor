using System.Threading.Tasks;

namespace OneSMonitor.Api.Services
{
    public record RacResult(string Output, string Error, int ExitCode);

    public interface IRacService
    {
        Task<RacResult> RunRacAsync(string racPath, string args, int timeoutSeconds = 30, bool logErrors = true);
        string EscapeRacParam(string param);
        int? GetPreferredPattern(string rasAddress);
        void SetPreferredPattern(string rasAddress, int index);
    }
}
