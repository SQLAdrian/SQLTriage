# check-logs.ps1 - Check application logs for errors
Write-Host "========================================" -ForegroundColor Cyan
Write-Host "Checking Application Logs for Errors" -ForegroundColor Cyan
Write-Host "========================================" -ForegroundColor Cyan
Write-Host

# Check if logs directory exists
if (-not (Test-Path "logs")) {
    Write-Host "No logs directory found." -ForegroundColor Red
    exit 1
}

# Find the most recent log files. Errors around a rotation boundary can land in the log just
# before the latest one, so this reads the last few rotated files, not only the newest - a "No
# entries found" verdict below is scoped to what was actually read, named explicitly.
$maxLogsChecked = 5
$logFiles = Get-ChildItem "logs\app-*.log" | Sort-Object LastWriteTime -Descending
if ($logFiles.Count -eq 0) {
    Write-Host "No log files found in logs directory." -ForegroundColor Red
    exit 1
}

$checkedLogs = @($logFiles | Select-Object -First $maxLogsChecked) | Sort-Object LastWriteTime
$latestLog = $logFiles[0]
Write-Host "Checking $($checkedLogs.Count) most recent log file(s) (newest: $($latestLog.Name)):" -ForegroundColor Green
foreach ($f in $checkedLogs) { Write-Host "  $($f.Name) (modified $($f.LastWriteTime))" -ForegroundColor Green }
Write-Host

# Read the content of every checked log file, oldest first, so "last N entries" stays chronological.
$logContent = foreach ($f in $checkedLogs) { Get-Content $f.FullName }

Write-Host "========================================" -ForegroundColor Yellow
Write-Host "Recent ERROR entries:" -ForegroundColor Yellow
Write-Host "========================================" -ForegroundColor Yellow
$errorEntries = $logContent | Where-Object { $_ -match "\[ERR\]|\[ERROR\]" } | Select-Object -Last 20
if ($errorEntries) {
    $errorEntries | ForEach-Object { Write-Host $_ -ForegroundColor Red }
} else {
    Write-Host "No ERROR entries found in the $($checkedLogs.Count) file(s) checked above." -ForegroundColor Green
}

Write-Host
Write-Host "========================================" -ForegroundColor Yellow
Write-Host "Recent FATAL entries:" -ForegroundColor Yellow
Write-Host "========================================" -ForegroundColor Yellow
$fatalEntries = $logContent | Where-Object { $_ -match "\[FTL\]|\[FATAL\]" } | Select-Object -Last 10
if ($fatalEntries) {
    $fatalEntries | ForEach-Object { Write-Host $_ -ForegroundColor Magenta }
} else {
    Write-Host "No FATAL entries found in the $($checkedLogs.Count) file(s) checked above." -ForegroundColor Green
}

Write-Host
Write-Host "========================================" -ForegroundColor Yellow
Write-Host "Recent Exception entries:" -ForegroundColor Yellow
Write-Host "========================================" -ForegroundColor Yellow
$exceptionEntries = $logContent | Where-Object { $_ -match "exception|Exception|EXCEPTION" } | Select-Object -Last 10
if ($exceptionEntries) {
    $exceptionEntries | ForEach-Object { Write-Host $_ -ForegroundColor Red }
} else {
    Write-Host "No Exception entries found." -ForegroundColor Green
}

Write-Host
Write-Host "========================================" -ForegroundColor Yellow
Write-Host "Last 20 log entries:" -ForegroundColor Yellow
Write-Host "========================================" -ForegroundColor Yellow
$logContent | Select-Object -Last 20 | ForEach-Object { 
    if ($_ -match "\[ERR\]|\[ERROR\]|\[FTL\]|\[FATAL\]") {
        Write-Host $_ -ForegroundColor Red
    } elseif ($_ -match "\[WRN\]|\[WARN\]") {
        Write-Host $_ -ForegroundColor Yellow
    } elseif ($_ -match "\[INF\]|\[INFO\]") {
        Write-Host $_ -ForegroundColor White
    } else {
        Write-Host $_ -ForegroundColor Gray
    }
}

Write-Host
$checkedBytes = ($checkedLogs | Measure-Object -Property Length -Sum).Sum
Write-Host "Total size of file(s) checked: $([math]::Round($checkedBytes / 1KB, 2)) KB" -ForegroundColor Cyan
Write-Host "Total lines: $($logContent.Count)" -ForegroundColor Cyan