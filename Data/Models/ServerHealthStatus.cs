/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;

namespace SQLTriage.Data.Models
{
    /// <summary>
    /// Severity levels for health indicators.
    /// </summary>
    public enum HealthSeverity
    {
        Unknown,
        Healthy,
        Warning,
        Critical
    }

    /// <summary>
    /// Represents the real-time health status of a server.
    /// Includes connection status plus all live health metrics.
    /// </summary>
    public class ServerHealthStatus : INotifyPropertyChanged
    {
        private bool _isLoading;
        private bool? _isOnline;
        private string? _errorMessage;
        private DateTime? _lastUpdated;

        // CPU metrics
        private int? _cpuPercent;
        private int? _otherCpuPercent;

        // Memory metrics
        private decimal? _bufferPoolMb;
        private decimal? _grantedMemoryMb;
        private int _requestsWaitingForMemory;

        // Blocking metrics
        private long _totalBlocked;
        private decimal _longestBlockedSeconds;
        private int? _lastBlockingMinutesAgo;

        // Thread metrics
        private int _totalThreads;
        private int _availableThreads;
        private int _threadsWaitingForCpu;
        private int _requestsWaitingForThreads;

        // Deadlocks
        private long _deadlockCount;
        private long _previousDeadlockCount;
        private bool _isFirstDeadlockRead = true;
        private int? _lastDeadlockMinutesAgo;

        // Waits
        private string? _topWaitType;
        private decimal _topWaitDurationSeconds;
        private TopWaitSource _topWaitSource;
        private double? _topWaitWindowMinutes;

        // Honest online (lane healthcheck-online, I1/C2): the parts NOT measured by the latest poll, with the reason.
        // Replaced as a whole on every poll (never mutated), so a page reading it mid-poll sees one poll's answer.
        // A part listed here shows "Not measured" and severity Unknown, whatever number this reused object still
        // holds from an earlier poll (HealthCheckService reuses one object per server for the deadlock delta).
        private IReadOnlyDictionary<HealthPart, string> _unmeasured = NoneUnmeasured;
        private static readonly IReadOnlyDictionary<HealthPart, string> NoneUnmeasured = new Dictionary<HealthPart, string>();

        // Last seen (C7): from SQLTriage's own blocking history. Exactly one of minutes / none-within / reason is set
        // by a poll that looked; none of them means nobody looked ("Last: Unknown").
        private int? _lastBlockingNoneWithinDays;
        private string? _lastBlockingNotRecordedReason;
        private int? _lastDeadlockNoneWithinDays;
        private string? _lastDeadlockNotRecordedReason;

        public string ServerId { get; set; } = "";
        public string ServerName { get; set; } = "";

        public bool IsLoading
        {
            get => _isLoading;
            set { _isLoading = value; OnPropertyChanged(); }
        }

        /// <summary>Whether the server answered the latest poll. The setter is internal and has ONE writer,
        /// HealthCheckService.ApplyPollOutcome (the I1 decision): census HealthCheckOnlineWriterCensusTests.</summary>
        public bool? IsOnline
        {
            get => _isOnline;
            internal set
            {
                _isOnline = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ConnectionSeverity));
                OnPropertyChanged(nameof(ConnectionStatusText));
            }
        }

        public string? ErrorMessage
        {
            get => _errorMessage;
            set { _errorMessage = value; OnPropertyChanged(); }
        }

        public DateTime? LastUpdated
        {
            get => _lastUpdated;
            set
            {
                _lastUpdated = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(LastUpdatedDisplay));
            }
        }

        public string LastUpdatedDisplay
        {
            get
            {
                if (!_lastUpdated.HasValue)
                    return "Never";

                var elapsed = DateTime.Now - _lastUpdated.Value;

                if (elapsed.TotalSeconds < 60)
                    return "Just now";

                if (elapsed.TotalMinutes < 60)
                    return $"{(int)elapsed.TotalMinutes}m ago";

                return $"{(int)elapsed.TotalHours}h ago";
            }
        }

        // CPU
        public int? CpuPercent
        {
            get => _cpuPercent;
            set
            {
                _cpuPercent = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(TotalCpuPercent));
                OnPropertyChanged(nameof(CpuSeverity));
                OnPropertyChanged(nameof(CpuDisplayText));
            }
        }

        public int? OtherCpuPercent
        {
            get => _otherCpuPercent;
            set
            {
                _otherCpuPercent = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(TotalCpuPercent));
                OnPropertyChanged(nameof(CpuSeverity));
                OnPropertyChanged(nameof(CpuDisplayText));
            }
        }

        public int? TotalCpuPercent
        {
            get
            {
                if (!_cpuPercent.HasValue && !_otherCpuPercent.HasValue) return null;
                return (_cpuPercent ?? 0) + (_otherCpuPercent ?? 0);
            }
        }

        public HealthSeverity CpuSeverity
        {
            get
            {
                if (!IsMeasured(HealthPart.Cpu)) return HealthSeverity.Unknown;
                var total = TotalCpuPercent;
                if (!total.HasValue) return HealthSeverity.Unknown;
                if (total >= 95) return HealthSeverity.Critical;
                if (total >= 80) return HealthSeverity.Warning;
                return HealthSeverity.Healthy;
            }
        }

        public string CpuDisplayText => !IsMeasured(HealthPart.Cpu) ? HealthCheckWording.NotMeasured
            : TotalCpuPercent.HasValue ? $"{TotalCpuPercent}%" : "--";

        // Memory
        public decimal? BufferPoolMb
        {
            get => _bufferPoolMb;
            set { _bufferPoolMb = value; OnPropertyChanged(); OnPropertyChanged(nameof(MemoryDisplayText)); }
        }

        public decimal? GrantedMemoryMb
        {
            get => _grantedMemoryMb;
            set { _grantedMemoryMb = value; OnPropertyChanged(); OnPropertyChanged(nameof(MemoryDisplayText)); }
        }

        public int RequestsWaitingForMemory
        {
            get => _requestsWaitingForMemory;
            set
            {
                _requestsWaitingForMemory = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(MemorySeverity));
                OnPropertyChanged(nameof(MemoryDisplayText));
            }
        }

        public HealthSeverity MemorySeverity
        {
            get
            {
                if (!IsMeasured(HealthPart.Memory)) return HealthSeverity.Unknown;
                if (_requestsWaitingForMemory > 0) return HealthSeverity.Critical;
                return HealthSeverity.Healthy;
            }
        }

        public string MemoryDisplayText
        {
            get
            {
                if (!IsMeasured(HealthPart.Memory)) return HealthCheckWording.NotMeasured;
                if (_requestsWaitingForMemory > 0) return $"{_requestsWaitingForMemory} waiting";
                if (_bufferPoolMb.HasValue) return $"{_bufferPoolMb.Value:F0} MB";
                return "--";
            }
        }

        // Blocking
        public long TotalBlocked
        {
            get => _totalBlocked;
            set
            {
                _totalBlocked = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(BlockingSeverity));
                OnPropertyChanged(nameof(BlockingDisplayText));
            }
        }

        public decimal LongestBlockedSeconds
        {
            get => _longestBlockedSeconds;
            set
            {
                _longestBlockedSeconds = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(BlockingSeverity));
                OnPropertyChanged(nameof(BlockingDisplayText));
            }
        }

        public HealthSeverity BlockingSeverity
        {
            get
            {
                if (!IsMeasured(HealthPart.Blocking)) return HealthSeverity.Unknown;
                if (_longestBlockedSeconds >= 60) return HealthSeverity.Critical;
                if (_totalBlocked >= 5) return HealthSeverity.Critical;
                if (_longestBlockedSeconds >= 10) return HealthSeverity.Warning;
                if (_totalBlocked >= 2) return HealthSeverity.Warning;
                if (_totalBlocked > 0) return HealthSeverity.Warning;
                return HealthSeverity.Healthy;
            }
        }

        public string BlockingDisplayText
        {
            get
            {
                if (!IsMeasured(HealthPart.Blocking)) return HealthCheckWording.NotMeasured;
                if (_totalBlocked == 0) return "0";
                return $"{_totalBlocked}";
            }
        }

        public int? LastBlockingMinutesAgo
        {
            get => _lastBlockingMinutesAgo;
            set { _lastBlockingMinutesAgo = value; OnPropertyChanged(); OnPropertyChanged(nameof(BlockingDetailText)); }
        }

        /// <summary>The Blocking card's "max" line, or "Not measured" when the blocking part was not read this poll.</summary>
        public string BlockingMaxDetailText => IsMeasured(HealthPart.Blocking)
            ? HealthCheckWording.BlockingMaxDetail(_longestBlockedSeconds) : HealthCheckWording.NotMeasured;

        // Threads
        public int TotalThreads
        {
            get => _totalThreads;
            set
            {
                _totalThreads = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ThreadsSeverity));
                OnPropertyChanged(nameof(ThreadsDisplayText));
            }
        }

        public int AvailableThreads
        {
            get => _availableThreads;
            set
            {
                _availableThreads = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ThreadsSeverity));
                OnPropertyChanged(nameof(ThreadsDisplayText));
            }
        }

        public int ThreadsWaitingForCpu
        {
            get => _threadsWaitingForCpu;
            set { _threadsWaitingForCpu = value; OnPropertyChanged(); }
        }

        public int RequestsWaitingForThreads
        {
            get => _requestsWaitingForThreads;
            set
            {
                _requestsWaitingForThreads = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ThreadsSeverity));
                OnPropertyChanged(nameof(ThreadsDisplayText));
            }
        }

        public HealthSeverity ThreadsSeverity
        {
            get
            {
                if (!IsMeasured(HealthPart.Threads)) return HealthSeverity.Unknown;
                if (_requestsWaitingForThreads > 0) return HealthSeverity.Critical;
                if (_threadsWaitingForCpu >= 20) return HealthSeverity.Warning;
                if (_totalThreads > 0 && _availableThreads < _totalThreads * 0.10) return HealthSeverity.Warning;
                return HealthSeverity.Healthy;
            }
        }

        public string ThreadsDisplayText
        {
            get
            {
                if (!IsMeasured(HealthPart.Threads)) return HealthCheckWording.NotMeasured;
                if (_requestsWaitingForThreads > 0) return $"{_requestsWaitingForThreads} starved";
                if (_threadsWaitingForCpu >= 20) return $"{_threadsWaitingForCpu} runnable";
                if (_totalThreads > 0 && _availableThreads < _totalThreads * 0.10) return "Low";
                return "OK";
            }
        }

        /// <summary>The Threads card's "available" line, or "Not measured" when the threads part was not read this poll.</summary>
        public string ThreadsAvailableDetailText => IsMeasured(HealthPart.Threads)
            ? HealthCheckWording.ThreadsAvailableDetail(_availableThreads, _totalThreads) : HealthCheckWording.NotMeasured;

        // Deadlocks
        // C2: the FIRST write is the delta baseline. A poll that did not read the deadlock counter must NOT write
        // here (not even 0): the next real read would then show "+<count since restart>" and Critical.
        public long DeadlockCount
        {
            get => _deadlockCount;
            set
            {
                if (_isFirstDeadlockRead)
                {
                    _previousDeadlockCount = value;
                    _isFirstDeadlockRead = false;
                }
                else
                {
                    _previousDeadlockCount = _deadlockCount;
                }
                _deadlockCount = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DeadlocksSinceLastCheck));
                OnPropertyChanged(nameof(DeadlockSeverity));
                OnPropertyChanged(nameof(DeadlockDisplayText));
            }
        }

        public long DeadlocksSinceLastCheck => _deadlockCount - _previousDeadlockCount;

        public HealthSeverity DeadlockSeverity
        {
            get
            {
                if (!IsMeasured(HealthPart.Deadlocks)) return HealthSeverity.Unknown;
                if (DeadlocksSinceLastCheck > 0) return HealthSeverity.Critical;
                return HealthSeverity.Healthy;
            }
        }

        public string DeadlockDisplayText => !IsMeasured(HealthPart.Deadlocks) ? HealthCheckWording.NotMeasured
            : DeadlocksSinceLastCheck > 0 ? $"+{DeadlocksSinceLastCheck}" : "0";

        public int? LastDeadlockMinutesAgo
        {
            get => _lastDeadlockMinutesAgo;
            set
            {
                _lastDeadlockMinutesAgo = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DeadlockDetailText));
            }
        }

        public string BlockingDetailText
        {
            get
            {
                if (IsMeasured(HealthPart.Blocking) && _totalBlocked > 0) return $"max: {_longestBlockedSeconds:F0}s";
                return LastSeenText(_lastBlockingMinutesAgo, _lastBlockingNoneWithinDays, _lastBlockingNotRecordedReason);
            }
        }

        public string DeadlockDetailText
        {
            get
            {
                if (IsMeasured(HealthPart.Deadlocks) && DeadlocksSinceLastCheck > 0) return $"+{DeadlocksSinceLastCheck} since last check";
                return LastSeenText(_lastDeadlockMinutesAgo, _lastDeadlockNoneWithinDays, _lastDeadlockNotRecordedReason);
            }
        }

        private static string LastSeenText(int? minutesAgo, int? noneWithinDays, string? notRecordedReason)
        {
            if (minutesAgo.HasValue) return HealthCheckWording.LastAgo(FormatMinutesAgo(minutesAgo.Value));
            if (noneWithinDays.HasValue) return HealthCheckWording.LastNoneWithin(noneWithinDays.Value);
            if (notRecordedReason != null) return HealthCheckWording.LastNotRecorded(notRecordedReason);
            return HealthCheckWording.LastUnknown;
        }

        /// <summary>Records what one poll found in the blocking history (C7): a minutes-ago, "none within N days",
        /// or "not recorded (reason)". All null = nobody looked.</summary>
        internal void SetLastBlocking(int? minutesAgo, int? noneWithinDays, string? notRecordedReason)
        {
            _lastBlockingNoneWithinDays = noneWithinDays;
            _lastBlockingNotRecordedReason = notRecordedReason;
            LastBlockingMinutesAgo = minutesAgo;
        }

        /// <inheritdoc cref="SetLastBlocking"/>
        internal void SetLastDeadlock(int? minutesAgo, int? noneWithinDays, string? notRecordedReason)
        {
            _lastDeadlockNoneWithinDays = noneWithinDays;
            _lastDeadlockNotRecordedReason = notRecordedReason;
            LastDeadlockMinutesAgo = minutesAgo;
        }

        private static string FormatMinutesAgo(int minutes)
        {
            if (minutes < 1) return "just now";
            if (minutes < 60) return $"{minutes}m ago";
            if (minutes < 1440) return $"{minutes / 60}h ago";
            if (minutes < 10080) return $"{minutes / 1440}d ago";
            return $"{minutes / 10080}w ago";
        }

        // Top Waits
        public string? TopWaitType
        {
            get => _topWaitType;
            set
            {
                _topWaitType = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(WaitDisplayText));
            }
        }

        public decimal TopWaitDurationSeconds
        {
            get => _topWaitDurationSeconds;
            set
            {
                _topWaitDurationSeconds = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(WaitDisplayText));
                OnPropertyChanged(nameof(WaitSeverity));
            }
        }

        /// <summary>Where <see cref="TopWaitType"/> came from (I5/C4).</summary>
        public TopWaitSource TopWaitSource
        {
            get => _topWaitSource;
            internal set { _topWaitSource = value; OnPropertyChanged(); OnPropertyChanged(nameof(WaitDisplayText)); OnPropertyChanged(nameof(WaitSeverity)); }
        }

        /// <summary>The minutes the stored window covered, when <see cref="TopWaitSource"/> is Window.</summary>
        public double? TopWaitWindowMinutes
        {
            get => _topWaitWindowMinutes;
            internal set { _topWaitWindowMinutes = value; OnPropertyChanged(); OnPropertyChanged(nameof(WaitDisplayText)); }
        }

        /// <summary>R3/C4: the 50/100 s thresholds apply ONLY to the windowed source (seconds of waiting over the
        /// last few minutes). A since-restart total is not a reading of now, so on that source this is Unknown.
        /// The thresholds were never calibrated for either source (LOW residual, not re-tuned).</summary>
        public HealthSeverity WaitSeverity
        {
            get
            {
                if (!IsMeasured(HealthPart.TopWait) || _topWaitSource != TopWaitSource.Window) return HealthSeverity.Unknown;
                if (_topWaitDurationSeconds >= 100) return HealthSeverity.Critical;
                if (_topWaitDurationSeconds >= 50) return HealthSeverity.Warning;
                return HealthSeverity.Healthy;
            }
        }

        public string WaitDisplayText
        {
            get
            {
                if (!IsMeasured(HealthPart.TopWait)) return HealthCheckWording.NotMeasured;
                if (_topWaitSource == TopWaitSource.Window)
                    return string.IsNullOrEmpty(_topWaitType)
                        ? HealthCheckWording.NoWaitInWindow(_topWaitWindowMinutes ?? 0)
                        : HealthCheckWording.WaitInWindow(_topWaitType, _topWaitDurationSeconds, _topWaitWindowMinutes ?? 0);
                if (string.IsNullOrEmpty(_topWaitType)) return "--";
                if (_topWaitSource == TopWaitSource.SinceRestart)
                    return HealthCheckWording.WaitSinceRestart(_topWaitType, _topWaitDurationSeconds);
                return $"{_topWaitType}: {_topWaitDurationSeconds:F0}s";
            }
        }

        // Overall Connection Severity
        public HealthSeverity ConnectionSeverity
        {
            get
            {
                if (!_isOnline.HasValue) return HealthSeverity.Unknown;
                if (!_isOnline.Value) return HealthSeverity.Critical;
                return HealthSeverity.Healthy;
            }
        }

        public string ConnectionStatusText
        {
            get
            {
                if (!_isOnline.HasValue) return HealthCheckWording.UnknownConnection;
                if (!_isOnline.Value) return HealthCheckWording.Offline;
                return AnyUnmeasured ? HealthCheckWording.OnlineSomeNotMeasured : HealthCheckWording.Online;
            }
        }

        // ── Honest online: the unmeasured record ───────────────────────────

        /// <summary>The parts the latest poll did not measure, each with its reason. Empty when every part was read.
        /// Written only by HealthCheckService.ApplyPollOutcome, as one new dictionary per poll.</summary>
        public IReadOnlyDictionary<HealthPart, string> Unmeasured
        {
            get => _unmeasured;
            internal set
            {
                _unmeasured = value ?? NoneUnmeasured;
                OnPropertyChanged(string.Empty);   // every display text and severity depends on it
            }
        }

        public bool IsMeasured(HealthPart part) => !_unmeasured.ContainsKey(part);

        public bool AnyUnmeasured => _unmeasured.Count > 0;

        /// <summary>"&lt;Part&gt;: not measured (&lt;reason&gt;)" for each unmeasured part, joined; null when nothing is
        /// unmeasured or the server is not online (an offline server's headline already says it).</summary>
        public string? UnmeasuredNote => _isOnline == true && AnyUnmeasured
            ? string.Join("; ", _unmeasured.OrderBy(kv => kv.Key).Select(kv => HealthCheckWording.PartNotMeasured(kv.Key, kv.Value)))
            : null;

        // Overall Health
        public HealthSeverity OverallSeverity
        {
            get
            {
                // The worst MEASURED severity (an unmeasured part's severity is Unknown, so it never reads Critical or
                // Warning here). C3(a): never Healthy while any part is unmeasured; Unknown instead.
                if (ConnectionSeverity == HealthSeverity.Critical || ConnectionSeverity == HealthSeverity.Unknown) return ConnectionSeverity;
                if (CpuSeverity == HealthSeverity.Critical) return HealthSeverity.Critical;
                if (MemorySeverity == HealthSeverity.Critical) return HealthSeverity.Critical;
                if (BlockingSeverity == HealthSeverity.Critical) return HealthSeverity.Critical;
                if (DeadlockSeverity == HealthSeverity.Critical) return HealthSeverity.Critical;
                if (ThreadsSeverity == HealthSeverity.Critical) return HealthSeverity.Critical;
                if (WaitSeverity == HealthSeverity.Critical) return HealthSeverity.Critical;

                // Check warnings
                if (CpuSeverity == HealthSeverity.Warning) return HealthSeverity.Warning;
                if (MemorySeverity == HealthSeverity.Warning) return HealthSeverity.Warning;
                if (BlockingSeverity == HealthSeverity.Warning) return HealthSeverity.Warning;
                if (ThreadsSeverity == HealthSeverity.Warning) return HealthSeverity.Warning;
                if (WaitSeverity == HealthSeverity.Warning) return HealthSeverity.Warning;

                if (AnyUnmeasured) return HealthSeverity.Unknown;
                return HealthSeverity.Healthy;
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
