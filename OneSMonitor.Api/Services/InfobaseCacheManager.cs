using System;
using System.Collections.Concurrent;

namespace OneSMonitor.Api.Services
{
    public interface IInfobaseCacheManager
    {
        bool TryGet(string ibId, out (string SessionsDeny, string JobsDeny, DateTime Timestamp) cached);
        void Update(string ibId, string? sessionsDeny, string? jobsDeny);
        void Invalidate(string ibId);
        void RemoveInvalidBases(IEnumerable<string> validIbIds);
    }

    public class InfobaseCacheManager : IInfobaseCacheManager
    {
        private readonly ConcurrentDictionary<string, (string SessionsDeny, string JobsDeny, DateTime Timestamp)> _cache = new();

        public bool TryGet(string ibId, out (string SessionsDeny, string JobsDeny, DateTime Timestamp) cached)
        {
            return _cache.TryGetValue(ibId, out cached);
        }

        public void Update(string ibId, string? sessionsDeny, string? jobsDeny)
        {
            _cache.AddOrUpdate(
                ibId,
                _ => (sessionsDeny ?? "off", jobsDeny ?? "off", DateTime.UtcNow),
                (_, existing) => (
                    sessionsDeny ?? existing.SessionsDeny,
                    jobsDeny ?? existing.JobsDeny,
                    DateTime.UtcNow)
            );
        }

        public void Invalidate(string ibId)
        {
            _cache.TryRemove(ibId, out _);
        }

        public void RemoveInvalidBases(IEnumerable<string> validIbIds)
        {
            var validSet = new HashSet<string>(validIbIds, StringComparer.OrdinalIgnoreCase);
            var toRemove = _cache.Keys.Where(k => !validSet.Contains(k)).ToList();
            foreach (var key in toRemove)
            {
                _cache.TryRemove(key, out _);
            }
        }
    }
}
