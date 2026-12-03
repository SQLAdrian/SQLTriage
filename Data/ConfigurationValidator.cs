/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data
{
    public class ConfigurationValidator
    {
        private readonly IConfiguration _config;
        private readonly ILogger<ConfigurationValidator> _logger;

        public ConfigurationValidator(IConfiguration config, ILogger<ConfigurationValidator> logger)
        {
            _config = config;
            _logger = logger;
        }

        public (bool IsValid, List<string> Errors) Validate()
        {
            var errors = new List<string>();

            // Connection String validation (optional — connections are managed via ServerConnectionManager)
            var connStr = _config.GetConnectionString("SqlServer");
            if (!string.IsNullOrWhiteSpace(connStr))
            {
                try
                {
                    var builder = new SqlConnectionStringBuilder(connStr);

                    var isIntegratedSecurity = builder.IntegratedSecurity;
                    var hasUserID = !string.IsNullOrEmpty(builder.UserID);

                    if (!isIntegratedSecurity && !hasUserID)
                        errors.Add("Connection string must use either Integrated Security or provide User ID");

                    if (string.IsNullOrEmpty(builder.DataSource))
                        errors.Add("Connection string must specify Data Source (Server)");
                }
                catch (Exception ex)
                {
                    errors.Add("Invalid connection string format: " + global::SQLTriage.Data.Services.SafeErrorText.ForSharedStore(ex, _logger));
                }
            }

            // Query Timeout (up to 3600s to support long-running diagnostic scripts)
            var timeout = CheckTimeout.ConfiguredSeconds(_config, out var timeoutUnreadable);
            if (timeoutUnreadable)
                _logger.LogWarning("{Key} is not a number, so SQLTriage uses the default of {Default} seconds", CheckTimeout.ConfigKey, CheckTimeout.DefaultSeconds);
            else if (timeout <= 0 || timeout > 3600)
                errors.Add("QueryTimeoutSeconds must be between 1 and 3600");

            // Integer keys below read through ConfigInt (ConfigIntKeyValueTests): a value that is not a number reads as
            // absent (the validator's own default, which passes its range check), warns once naming the key and the default
            // the app then uses, and adds no error. A number out of range is still an error.

            // Max Query Rows
            var maxRows = ReadInt("MaxQueryRows", QueryExecutor.DefaultMaxQueryRows, QueryExecutor.DefaultMaxQueryRows);
            if (maxRows <= 0 || maxRows > 100000)
                errors.Add("MaxQueryRows must be between 1 and 100000");

            // Refresh Interval (optional — may be set in user-settings.json instead)
            var refreshInterval = ReadInt("RefreshIntervalSeconds", 0, UserSettingsService.UserSettings.DefaultRefreshIntervalSeconds);
            if (refreshInterval != 0 && (refreshInterval < 1 || refreshInterval > 3600))
                errors.Add("RefreshIntervalSeconds must be between 1 and 3600");

            // Log Level
            var logLevel = _config["Logging:LogLevel:Default"];
            if (string.IsNullOrEmpty(logLevel))
                _logger.LogWarning("Logging:LogLevel:Default is not set — Serilog defaults will apply");
            else if (!IsValidLogLevel(logLevel))
                errors.Add($"Invalid log level '{logLevel}'. Valid values: Trace, Debug, Information, Warning, Error, Critical");

            // Cache settings
            var cacheSizeMB = ReadInt("MaxCacheSizeMB", 0, global::SQLTriage.Data.Caching.CacheEvictionService.DefaultMaxCacheSizeMB);
            if (cacheSizeMB != 0 && cacheSizeMB < 10)
                errors.Add("MaxCacheSizeMB must be at least 10 when specified");

            var cacheEvictionHours = ReadInt("CacheEvictionHours", 0, global::SQLTriage.Data.Caching.CacheEvictionService.DefaultEvictionHours);
            if (cacheEvictionHours != 0 && (cacheEvictionHours < 1 || cacheEvictionHours > 720))
                errors.Add("CacheEvictionHours must be between 1 and 720");

            // Connection pool
            // The value the pool uses when MaxSize is not a number: MaxPerServer, else its default (SqlConnectionPoolService ctor).
            var poolSize = ReadInt("ConnectionPool:MaxSize", 0,
                usedDefault: ConfigInt.Read(_config, "ConnectionPool:MaxPerServer", SqlConnectionPoolService.DefaultMaxPerServer));
            if (poolSize != 0 && (poolSize < 5 || poolSize > 500))
                errors.Add("ConnectionPool:MaxSize must be between 5 and 500");

            // Audit log retention
            var auditRetention = ReadInt("AuditLogRetentionDays", 0, null);
            if (auditRetention != 0 && (auditRetention < 1 || auditRetention > 365))
                errors.Add("AuditLogRetentionDays must be between 1 and 365");

            // Validate TrustServerCertificate setting
            var trustCert = _config.GetValue<bool>("TrustServerCertificate", false);
            if (trustCert)
                _logger.LogWarning("TrustServerCertificate is enabled — only use in development/test environments");

            var isValid = !errors.Any();
            if (isValid)
                _logger.LogInformation("Configuration validation passed");
            else
                _logger.LogError("Configuration validation failed: {Errors}", string.Join(", ", errors));

            return (isValid, errors);
        }

        /// <summary>
        /// Reads an integer key through <see cref="ConfigInt"/>. A value that is not a number returns <paramref name="checkDefault"/>
        /// (which passes this validator's range check) and warns once, naming the key and <paramref name="usedDefault"/>, the
        /// value the app's readers then use (null: the key has no reader outside this validator, so it is simply not set).
        /// </summary>
        private int ReadInt(string key, int checkDefault, int? usedDefault)
        {
            var value = ConfigInt.Read(_config, key, checkDefault, out var unreadable);
            if (unreadable)
            {
                if (usedDefault is { } d)
                    _logger.LogWarning("{Key} is not a number, so SQLTriage uses {Used}", key, d);
                else
                    _logger.LogWarning("{Key} is not a number, so SQLTriage reads it as not set", key);
            }
            return value;
        }

        private static bool IsValidLogLevel(string level)
        {
            return level?.ToLowerInvariant() switch
            {
                "trace" => true,
                "debug" => true,
                "information" => true,
                "warning" => true,
                "error" => true,
                "critical" => true,
                _ => false
            };
        }
    }
}
