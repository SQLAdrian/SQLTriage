/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data.Caching
{
    /// <summary>
    /// Runs periodic cache eviction on a timer (default: every 5 minutes).
    /// Removes rows from all liveQueries cache tables where fetched_at is older
    /// than the configured threshold (default: 24 hours).
    /// Uses a SemaphoreSlim to prevent overlapping executions.
    /// </summary>
    public class CacheEvictionService : IDisposable
    {
        /// <summary><c>CacheEvictionHours</c> when it is absent, not a number, or not above zero here.</summary>
        public const int DefaultEvictionHours = 24;

        /// <summary><c>MaxCacheSizeMB</c> when it is absent or not a number (ConfigInt; ConfigIntKeyValueTests).</summary>
        public const int DefaultMaxCacheSizeMB = 500;

        private readonly liveQueriesCacheStore _cache;
        private readonly TimeSpan _evictionThreshold;
        private readonly TimeSpan _interval;
        private readonly long _maxCacheSizeBytes;
        private readonly MemoryMonitorService? _memoryMonitor;
        private readonly ILogger<CacheEvictionService> _logger;
        private readonly CancellationTokenSource _cts = new();
        private readonly SemaphoreSlim _evictionLock = new(1, 1);
        private Task? _loopTask;
        private bool _disposed;

        public CacheEvictionService(liveQueriesCacheStore cache, IConfiguration config, ILogger<CacheEvictionService> logger, MemoryMonitorService? memoryMonitor = null)
        {
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _logger = logger;
            _memoryMonitor = memoryMonitor;

            // Both keys read through ConfigInt, as every other reader of them does, so all readers agree on what is a
            // number (ConfigIntKeyValueTests). Hours not above zero keep this reader's own rule: the default.
            var hours = ConfigInt.Read(config, "CacheEvictionHours", DefaultEvictionHours);
            if (hours <= 0) hours = DefaultEvictionHours;
            _evictionThreshold = TimeSpan.FromHours(hours);

            // Default max cache size: 500MB (config value is in MB); not a number reads as absent (ConfigInt).
            _maxCacheSizeBytes = (long)ConfigInt.Read(config, "MaxCacheSizeMB", DefaultMaxCacheSizeMB) * 1024 * 1024;

            // Run eviction every 5 minutes
            _interval = TimeSpan.FromMinutes(5);

            if (_memoryMonitor != null)
            {
                _memoryMonitor.MemoryPressureChanged += OnMemoryPressureChanged;
            }
        }

        /// <summary>
        /// Starts the periodic eviction loop.
        /// </summary>
        public void Start()
        {
            _loopTask = Task.Run(EvictionLoopAsync);
        }

        /// <summary>
        /// Stops the periodic eviction loop gracefully.
        /// </summary>
        public void Stop()
        {
            _cts.Cancel();
        }

        private async Task EvictionLoopAsync()
        {
            // K5: the stop token, read once. A catch filter that read _cts.Token after Dispose would throw inside the
            // filter, and the stop would then be logged as a failure.
            var stopToken = _cts.Token;
            while (!_cts.Token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(_interval, _cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                // Skip if previous eviction is still running
                if (!await _evictionLock.WaitAsync(0))
                {
                    _logger.LogWarning("Previous cache eviction still running; skipping this cycle to prevent overlap");
                    continue;
                }

                try
                {
                    await RunEvictionAsync(_cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, stopToken))
                {
                    // K5: the service is stopping: not a failure. Census: CancelledReadLoggedAsFailureCensusTests.
                    CancellationClassifier.LogCoincident(_logger, ex);
                    if (stopToken.IsCancellationRequested) break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Cache eviction failed");
                }
                finally
                {
                    _evictionLock.Release();
                }
            }
        }

        private async Task RunEvictionAsync(CancellationToken cancellationToken)
        {
            // Time-based eviction
            await _cache.EvictOlderThanAsync(_evictionThreshold);

            // Size-based eviction
            await _cache.EnforceSizeLimitAsync(_maxCacheSizeBytes);
        }

        private void OnMemoryPressureChanged(object? sender, MemoryPressureEventArgs e)
        {
            if (e.IsUnderPressure)
            {
                _ = RunPressureEvictionAsync();
            }
        }

        private async Task RunPressureEvictionAsync()
        {
            if (!await _evictionLock.WaitAsync(0)) return; // skip if eviction running
            try
            {
                // Genuinely aggressive: under pressure keep only the last 2 hours and squeeze the
                // cache to half its normal size cap. The routine pass already evicts >24h, so the
                // previous 24h call here was a no-op against recent bloat (which is what causes pressure).
                await _cache.EvictOlderThanAsync(TimeSpan.FromHours(2));
                await _cache.EnforceSizeLimitAsync(_maxCacheSizeBytes / 2);
                _logger.LogWarning("Aggressive cache eviction (last 2h, half size cap) triggered due to memory pressure");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Memory pressure eviction failed");
            }
            finally
            {
                _evictionLock.Release();
            }
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _cts.Cancel();
                if (_memoryMonitor != null)
                {
                    _memoryMonitor.MemoryPressureChanged -= OnMemoryPressureChanged;
                }
                _cts.Dispose();
                _evictionLock.Dispose();
                _disposed = true;
            }
        }
    }
}
