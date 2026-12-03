/* In the name of God, the Merciful, the Compassionate */

using Microsoft.Extensions.Logging;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    // BM:ForecastService.Class — linear regression forecasting for time-series metrics
    /// <summary>
    /// Provides linear regression-based forecasting for time-series metrics.
    /// Uses cached historical data to predict when thresholds will be breached.
    /// </summary>
    public class ForecastService
    {
        private readonly liveQueriesCacheStore _cache;
        private readonly ILogger<ForecastService> _logger;

        public ForecastService(liveQueriesCacheStore cache, ILogger<ForecastService> logger)
        {
            _cache = cache;
            _logger = logger;
        }

        /// <summary>
        /// Result of a forecast calculation.
        /// </summary>
        public record ForecastResult
        {
            /// <summary>Current value (latest data point).</summary>
            public double CurrentValue { get; init; }
            /// <summary>Slope per day (rate of change).</summary>
            public double SlopePerDay { get; init; }
            /// <summary>Predicted days until the threshold is reached. Null if trend is flat or moving away.</summary>
            public double? DaysUntilThreshold { get; init; }
            /// <summary>Predicted date when threshold is reached. Null if not applicable.</summary>
            public DateTime? PredictedDate { get; init; }
            /// <summary>R-squared value (0-1) indicating fit quality. Above 0.5 is reasonable.</summary>
            public double RSquared { get; init; }
            /// <summary>Number of data points used for the regression.</summary>
            public int DataPointCount { get; init; }
            /// <summary>Whether the forecast is reliable (enough data + reasonable R²).</summary>
            public bool IsReliable => DataPointCount >= 10 && RSquared >= 0.3;

            /// <summary>
            /// Whether <see cref="SlopePerDay"/> came out of a fitted regression at all. Defaults to
            /// FALSE, so a result assembled by hand claims no direction until something sets it —
            /// <see cref="CalculateLinearForecast"/> sets it on the one path that actually fits a
            /// line, and not on the degenerate path where every observation shares a timestamp and
            /// the slope is returned as a hardcoded 0.
            ///
            /// <para>2026-08-09. /capacity-planning built its disk rows by hand from a single live
            /// <c>dm_os_volume_stats</c> reading with <c>SlopePerDay = 0, DataPointCount = 1</c> —
            /// no regression anywhere — and the card then printed a "Stable" badge, "Trend:
            /// +0.00 GB/day" and "R²: 0.000" for every volume. Same over-claim class as SR-11: a
            /// zero that is the absence of a measurement, rendered as the measurement of an absence.
            /// Read <see cref="MeasuredSlopePerDay"/>, never <see cref="SlopePerDay"/>, to decide
            /// what to print.</para>
            /// </summary>
            public bool SlopeFitted { get; init; }

            /// <summary>
            /// The rate of change, or null when no line was ever fitted. Same shape and the same
            /// reason as <c>ExecutiveHealthScore.MeasuredScore</c>: <see cref="SlopePerDay"/> has to
            /// hold a double whatever happened, so the placeholder 0 must exist; printing it is the
            /// defect.
            /// </summary>
            public double? MeasuredSlopePerDay => SlopeFitted ? SlopePerDay : null;

            /// <summary>The wording of <see cref="CapNote"/>; {0} is the store's point cap.</summary>
            public const string CapNoteFormat = "fitted on the newest {0:N0} stored points of this panel; older points were not read";

            /// <summary>
            /// T3-R2 row S6 (W1R3, lane antigravity-waves-1-7-land): set when the history read behind this forecast was
            /// CUT by the store's point cap, so the line was fitted on the newest points only. Null when the whole
            /// lookback was read. A page that shows the forecast shows this beside it (Pages/CapacityPlanning.razor).
            /// Guard: A2Tail3SiteTests.
            /// </summary>
            public string? CapNote { get; init; }
        }

        /// <summary>
        /// Calculates a linear forecast for when a metric will reach a threshold.
        /// </summary>
        /// <param name="queryId">The panel/query ID in the cache.</param>
        /// <param name="instanceKey">The instance key in the cache.</param>
        /// <param name="seriesName">Which series within the query to forecast (e.g., "Processor Time %").</param>
        /// <param name="threshold">The threshold value to predict against.</param>
        /// <param name="lookbackHours">How many hours of historical data to use. Default 168 (7 days).</param>
        public async Task<ForecastResult?> ForecastAsync(
            string queryId, string instanceKey, string seriesName,
            double threshold, int lookbackHours = 168)
        {
            try
            {
                var from = DateTime.UtcNow.AddHours(-lookbackHours);
                var to = DateTime.UtcNow;
                var data = await _cache.GetTimeSeriesAsync(queryId, instanceKey, from, to);

                var filtered = data
                    .Where(p => string.Equals(p.Series, seriesName, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(p => p.Time)
                    .ToList();

                if (filtered.Count < 5)
                    return null;

                var forecast = CalculateLinearForecast(filtered, threshold);
                // T3-R2 row S6: a cut read is said on the result, never silent (the cap counts every series of the panel).
                return data is CappedTimeSeries { CapHit: true } cut
                    ? forecast with { CapNote = string.Format(System.Globalization.CultureInfo.CurrentCulture, ForecastResult.CapNoteFormat, cut.Cap) }
                    : forecast;
            }
            catch (Exception ex)
            {
                // T3-R13: a forecast that failed is said at Warning, naming the panel and the series. Guard: A2Tail3SiteTests.T3R13_a_forecast_that_throws_is_logged_at_warning_with_its_query_and_series.
                _logger.LogWarning(ex, "Forecast calculation failed for {QueryId}/{Series}", queryId, seriesName);
                return null;
            }
        }

        /// <summary>
        /// Forecasts a series for every instance that has cached data for the query,
        /// discovered from the cache itself (there is no aggregate "__all__" key).
        /// </summary>
        public async Task<List<(string InstanceKey, ForecastResult Result)>> ForecastAllInstancesAsync(
            string queryId, string seriesName, double threshold, int lookbackHours = 168)
        {
            var results = new List<(string, ForecastResult)>();
            try
            {
                var from = DateTime.UtcNow.AddHours(-lookbackHours);
                var to = DateTime.UtcNow;
                foreach (var instanceKey in await _cache.GetTimeSeriesInstanceKeysAsync(queryId, from, to))
                {
                    var result = await ForecastAsync(queryId, instanceKey, seriesName, threshold, lookbackHours);
                    if (result != null)
                        results.Add((instanceKey, result));
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Per-instance forecast enumeration failed for {QueryId}/{Series}", queryId, seriesName);
            }
            return results;
        }

        /// <summary>
        /// Runs linear regression on the data points and predicts threshold breach.
        /// </summary>
        public static ForecastResult CalculateLinearForecast(List<TimeSeriesPoint> data, double threshold)
        {
            var baseTime = data[0].Time;
            int n = data.Count;

            // X = hours since first point, Y = value
            double sumX = 0, sumY = 0, sumXY = 0, sumX2 = 0, sumY2 = 0;
            for (int i = 0; i < n; i++)
            {
                double x = (data[i].Time - baseTime).TotalHours;
                double y = data[i].Value;
                sumX += x;
                sumY += y;
                sumXY += x * y;
                sumX2 += x * x;
                sumY2 += y * y;
            }

            double meanX = sumX / n;
            double meanY = sumY / n;
            double denom = sumX2 - n * meanX * meanX;

            // No spread on X (every observation shares a timestamp), so no line can be fitted. The 0
            // below is the absence of a slope, not a measured flat one — SlopeFitted stays false.
            if (Math.Abs(denom) < 1e-10)
                return new ForecastResult
                {
                    CurrentValue = data[^1].Value,
                    SlopePerDay = 0,
                    DataPointCount = n,
                    RSquared = 0
                };

            double slope = (sumXY - n * meanX * meanY) / denom;  // per hour
            double intercept = meanY - slope * meanX;

            // R-squared
            double ssRes = 0, ssTot = 0;
            for (int i = 0; i < n; i++)
            {
                double x = (data[i].Time - baseTime).TotalHours;
                double predicted = slope * x + intercept;
                ssRes += (data[i].Value - predicted) * (data[i].Value - predicted);
                ssTot += (data[i].Value - meanY) * (data[i].Value - meanY);
            }
            double rSquared = ssTot > 0 ? 1 - ssRes / ssTot : 0;

            double slopePerDay = slope * 24;
            double currentValue = data[^1].Value;
            double currentX = (data[^1].Time - baseTime).TotalHours;

            // Predict when threshold is reached
            double? daysUntil = null;
            DateTime? predictedDate = null;

            if (Math.Abs(slope) > 1e-10)
            {
                double hoursToThreshold = (threshold - (slope * currentX + intercept)) / slope;
                if (hoursToThreshold > 0) // Only if threshold is in the future
                {
                    // T3-R13 invariant: a breach past DateTime.MaxValue (or a not-finite one) is "no date", never a throw. Guard: A2Tail3SiteTests.T3R13_a_breach_past_the_last_date_is_no_date_and_no_exception.
                    if (hoursToThreshold <= (DateTime.MaxValue - data[^1].Time).TotalHours - 24)   // one day of margin: TotalHours is a rounded double
                    {
                        daysUntil = hoursToThreshold / 24;
                        predictedDate = data[^1].Time.AddHours(hoursToThreshold);
                    }
                }
            }

            return new ForecastResult
            {
                CurrentValue = currentValue,
                SlopePerDay = slopePerDay,
                DaysUntilThreshold = daysUntil,
                PredictedDate = predictedDate,
                RSquared = Math.Max(0, rSquared),
                DataPointCount = n,
                SlopeFitted = true          // the one path that fits a line
            };
        }
    }
}
