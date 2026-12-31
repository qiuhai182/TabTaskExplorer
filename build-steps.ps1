param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('prepare', 'publish-ok', 'publish-fail', 'stage-fail')]
    [string]$Step,
    [string]$Root = '',
    [string]$Output = '',
    [string]$Log = '',
    [string]$Mode = 'true',
    [string]$Config = 'Release',
    [string]$Rid = 'win-x64',
    [string]$StartClock = '',
    [string]$Stage1Clock = '',
    [string]$Stage2Clock = '',
    [string]$StageClock = '',
    [string]$PublishStart = '',
    [string]$PublishEnd = '',
    [string]$Stage = '',
    [int]$ExitCode = 0
)

try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false) } catch { }
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$utf8Strict = New-Object System.Text.UTF8Encoding($false, $true)

$script:LogBuffer = New-Object 'System.Collections.Generic.List[string]'

function Add-BuildLog([string]$message) {
    if ([string]::IsNullOrEmpty($script:Log)) { return }
    $script:LogBuffer.Add($message)
}

function Flush-BuildLog {
    if ([string]::IsNullOrEmpty($script:Log) -or $script:LogBuffer.Count -eq 0) { return }
    $text = ($script:LogBuffer -join [Environment]::NewLine) + [Environment]::NewLine
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    [System.IO.File]::AppendAllText($script:Log, $text, $script:utf8NoBom)
    $sw.Stop()
    $script:LogBuffer.Clear()
    if ($sw.Elapsed.TotalMilliseconds -gt 1000) {
        Write-Host ('      提示: 日志落盘耗时 ' + (Format-Elapsed $sw.Elapsed.TotalSeconds)) -ForegroundColor DarkGray
    }
}

function Get-ClockSeconds([string]$clock) {
    $m = [regex]::Match($clock, '(\d{1,2}):(\d{1,2}):(\d{1,2})[.,](\d{1,2})')
    if (-not $m.Success) { return 0.0 }
    return ([int]$m.Groups[1].Value * 3600 + [int]$m.Groups[2].Value * 60 + [int]$m.Groups[3].Value + [int]$m.Groups[4].Value / 100.0)
}

function Get-ElapsedSeconds([string]$startClock) {
    $diff = (Get-ClockSeconds (Get-Date).ToString('HH:mm:ss.ff')) - (Get-ClockSeconds $startClock)
    if ($diff -lt 0) { $diff += 86400.0 }
    return [Math]::Max(0.0, $diff)
}

function Get-StageElapsed([string]$stageClock) {
    if ([string]::IsNullOrEmpty($stageClock)) { return 0.0 }
    return (Get-ElapsedSeconds $stageClock)
}

function Format-Elapsed([double]$seconds) {
    if ($seconds -ge 60.0) {
        $minutes = [int][Math]::Floor($seconds / 60.0)
        return ('{0}m {1:0.0}s' -f $minutes, ($seconds - $minutes * 60.0))
    }
    return ('{0:0.0}s' -f $seconds)
}

function Format-LogSize([string]$path) {
    if ([string]::IsNullOrEmpty($path) -or -not (Test-Path -LiteralPath $path)) { return '0.0 KB' }
    return ('{0:0.0} KB' -f ((Get-Item -LiteralPath $path).Length / 1KB))
}

function Write-Banner {
    $modeText = if ($script:Mode -eq 'true') { '自包含单文件（无需 .NET 运行时）' } else { '框架依赖单文件（需 .NET 10 运行时）' }
    Write-Host '============================================================' -ForegroundColor DarkCyan
    Write-Host ' TabTaskExplorer 构建' -ForegroundColor Cyan
    Write-Host (' 模式: {0}' -f $modeText) -ForegroundColor Gray
    Write-Host (' 输出: {0}' -f (Join-Path $script:Output 'TabTaskExplorer.exe')) -ForegroundColor Gray
    Write-Host (' 日志: {0}' -f $script:Log) -ForegroundColor Gray
    Write-Host '============================================================' -ForegroundColor DarkCyan
}

function Write-StageHeader([int]$index, [string]$title) {
    Write-Host ''
    Write-Host ('[{0}/3] {1}' -f $index, $title) -ForegroundColor Cyan
}

function Write-StageResult([bool]$ok, [double]$seconds, [string]$summary) {
    $status = if ($ok) { '成功' } else { '失败' }
    $color = if ($ok) { 'Green' } else { 'Red' }
    Write-Host ('      状态: {0}  耗时: {1}' -f $status, (Format-Elapsed $seconds)) -ForegroundColor $color
    if (-not [string]::IsNullOrEmpty($summary)) {
        Write-Host ('      摘要: {0}' -f $summary) -ForegroundColor Gray
    }
}

function Write-Advice([string]$reason, [string]$next) {
    Write-Host ('      原因: {0}' -f $reason) -ForegroundColor Red
    Write-Host ('      下一步: {0}' -f $next) -ForegroundColor Yellow
}

function Write-SuccessFooter([double]$publishSeconds, [double]$totalSeconds) {
    $artifact = Join-Path $script:Output 'TabTaskExplorer.exe'
    $timeText = '未知'
    $sizeText = '未知'
    if (Test-Path -LiteralPath $artifact) {
        $f = Get-Item -LiteralPath $artifact
        $timeText = $f.LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss')
        $sizeText = ('{0:N0} bytes' -f $f.Length)
    }
    Write-Host ''
    Write-Host '============================================================' -ForegroundColor DarkGreen
    Write-Host (' 构建成功  总耗时: {0}  发布耗时: {1}' -f (Format-Elapsed $totalSeconds), (Format-Elapsed $publishSeconds)) -ForegroundColor Green
    Write-Host (' 产物: {0}' -f $artifact) -ForegroundColor White
    Write-Host (' 时间: {0}  大小: {1}' -f $timeText, $sizeText) -ForegroundColor Gray
    Write-Host (' 日志: {0} ({1})' -f $script:Log, (Format-LogSize $script:Log)) -ForegroundColor Gray
    Write-Host ' 下一步: 运行 start.bat 启动程序，或运行 build.bat framework 生成框架依赖版' -ForegroundColor Yellow
    Write-Host '============================================================' -ForegroundColor DarkGreen
}

function Write-FailureFooter([string]$stageName, [string]$reason, [string]$next) {
    Write-Host ''
    Write-Host '============================================================' -ForegroundColor DarkRed
    Write-Host (' 构建失败  阶段: {0}  总耗时: {1}' -f $stageName, (Format-Elapsed (Get-ElapsedSeconds $script:StartClock))) -ForegroundColor Red
    Write-Host (' 原因: {0}' -f $reason) -ForegroundColor Red
    Write-Host (' 下一步: {0}' -f $next) -ForegroundColor Yellow
    Write-Host (' 详细日志: {0} ({1})' -f $script:Log, (Format-LogSize $script:Log)) -ForegroundColor Gray
    Write-Host '============================================================' -ForegroundColor DarkRed
}

function Get-ErrorLines([string]$path, [int]$limit) {
    if ([string]::IsNullOrEmpty($path) -or -not (Test-Path -LiteralPath $path)) { return @() }
    $patterns = @(': error ', 'error NU', 'error MSB', 'error AVLN', 'UnauthorizedAccessException', 'being used by another process', 'NETSDK_')
    $lines = @()
    foreach ($raw in [System.IO.File]::ReadAllLines($path)) {
        foreach ($p in $patterns) {
            if ($raw.Contains($p)) {
                $line = $raw.Trim()
                if ($line.Length -gt 220) { $line = $line.Substring(0, 220) + '...' }
                if ($lines -notcontains $line) { $lines += $line }
                break
            }
        }
        if ($lines.Count -ge $limit) { break }
    }
    return $lines
}

function Invoke-Normalize {
    Write-StageHeader 1 '编码归一化（源码转 UTF-8 BOM）'
    Add-BuildLog ('===== [1/3] 编码归一化 开始 {0} =====' -f (Get-Date).ToString('yyyy-MM-dd HH:mm:ss'))
    $utf8Bom = New-Object System.Text.UTF8Encoding($true)
    $gbk = [System.Text.Encoding]::GetEncoding(936)
    $replacement = [string][char]0xFFFD
    $root = $script:Root.TrimEnd('\')
    $codeFiles = @(Get-ChildItem (Join-Path $root 'src') -Recurse -File -Include *.cs, *.axaml, *.csproj, *.props, *.md, *.json, *.editorconfig)
    $done = 0
    $rewritten = 0
    $skippedCount = 0
    $skippedText = ''
    $brokenCount = 0
    $brokenText = ''
    foreach ($file in $codeFiles) {
        try {
            $bytes = [System.IO.File]::ReadAllBytes($file.FullName)
            $hasBom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
            if ($hasBom) {
                $text = $utf8Strict.GetString($bytes, 3, $bytes.Length - 3)
            } else {
                try { $text = $utf8Strict.GetString($bytes) } catch { $text = $gbk.GetString($bytes) }
            }
            $needsWrite = -not $hasBom
            while ($text.Length -gt 0 -and $text[0] -eq [char]0xFEFF) { $text = $text.Substring(1); $needsWrite = $true }
            if ($text.StartsWith('?<') -or $text.StartsWith('?using')) { $text = $text.Substring(1); $needsWrite = $true }
            if ($text.Contains($replacement)) {
                $brokenCount = $brokenCount + 1
                $brokenText = $brokenText + 'ENCODING-BROKEN: ' + $file.FullName + [Environment]::NewLine
            }
            if ($needsWrite) {
                [System.IO.File]::WriteAllText($file.FullName, $text, $utf8Bom)
                $rewritten = $rewritten + 1
            }
            $done = $done + 1
        } catch {
            $skippedCount = $skippedCount + 1
            $skippedText = $skippedText + 'WARNING: encoding normalization skipped locked or unreadable file: ' + $file.FullName + [Environment]::NewLine
        }
    }
    $scripts = 'build.bat,upLoad.sh,start.bat,stop.bat,restart.bat'.Split(',') | ForEach-Object { Join-Path $root $_ } | Where-Object { Test-Path $_ }
    $scriptDone = 0
    foreach ($file in $scripts) {
        try {
            $bytes = [System.IO.File]::ReadAllBytes($file)
            $hasBom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
            if ($hasBom) {
                $text = $utf8Strict.GetString($bytes, 3, $bytes.Length - 3)
                [System.IO.File]::WriteAllText($file, $text, $utf8NoBom)
                $rewritten = $rewritten + 1
            }
            $scriptDone = $scriptDone + 1
        } catch {
            $skippedCount = $skippedCount + 1
            $skippedText = $skippedText + 'WARNING: encoding normalization skipped locked or unreadable file: ' + $file + [Environment]::NewLine
        }
    }
    if ($skippedText) { Add-BuildLog $skippedText.TrimEnd() }
    if ($brokenText) { Add-BuildLog $brokenText.TrimEnd() }
    Add-BuildLog ('Step 0 encoding normalization complete: processed {0} source + {1} script file(s), rewritten {2}, skipped {3}, broken {4}' -f $done, $scriptDone, $rewritten, $skippedCount, $brokenCount)
    if ($brokenCount -gt 0) {
        $summary = ('处理 {0} 个源码 + {1} 个脚本，重写 {2} 个，跳过 {3} 个，损坏 {4} 个' -f $done, $scriptDone, $rewritten, $skippedCount, $brokenCount)
        Write-StageResult $false (Get-StageElapsed $script:Stage1Clock) $summary
        Write-Advice ('{0} 个源文件含 U+FFFD 替换字符（明细见日志）' -f $brokenCount) '按日志中的 ENCODING-BROKEN 行修复文件编码后重跑 build.bat'
        return 1
    }
    $summary = ('校验 {0} 个源码 + {1} 个脚本，重写 {2} 个，跳过 {3} 个，损坏 0 个' -f $done, $scriptDone, $rewritten, $skippedCount)
    if ($skippedCount -gt 0) { $summary += '（锁定文件警告见日志）' }
    Write-StageResult $true (Get-StageElapsed $script:Stage1Clock) $summary
    return 0
}

function Invoke-Preflight {
    Write-StageHeader 2 '占用预检（进程与输出文件）'
    Add-BuildLog ('===== [2/3] 占用预检 开始 {0} =====' -f (Get-Date).ToString('yyyy-MM-dd HH:mm:ss'))
    $target = Join-Path $script:Output 'TabTaskExplorer.exe'
    $procs = @(Get-Process -Name TabTaskExplorer -ErrorAction SilentlyContinue)
    if ($procs.Count -gt 0) {
        $pidText = (($procs | ForEach-Object { $_.Id }) -join ',')
        Add-BuildLog ('ERROR: TabTaskExplorer.exe is running (PID=' + $pidText + '); exit it (or run stop.bat) before building.')
        Write-StageResult $false (Get-StageElapsed $script:Stage2Clock) ('发现 {0} 个运行中进程，PID={1}' -f $procs.Count, $pidText)
        Write-Advice ('TabTaskExplorer.exe 正在运行（PID={0}），输出文件会被锁定' -f $pidText) '运行 stop.bat 或退出程序后重跑 build.bat'
        return 3
    }
    if (-not (Test-Path -LiteralPath $target)) {
        Add-BuildLog ('Preflight: output artifact does not exist yet: ' + $target)
        Write-StageResult $true (Get-StageElapsed $script:Stage2Clock) '无运行中进程，输出文件尚不存在（首次构建）'
        return 0
    }
    try {
        $stream = [System.IO.File]::Open($target, 'Open', 'ReadWrite', 'None')
        $stream.Close()
    } catch {
        Add-BuildLog ('ERROR: TabTaskExplorer.exe is running or output file is locked: ' + $target)
        Write-StageResult $false (Get-StageElapsed $script:Stage2Clock) '输出文件被其他进程占用'
        Write-Advice ('输出文件无法独占打开：{0}' -f $target) '关闭占用该文件的程序（或运行 stop.bat）后重跑 build.bat'
        return 2
    }
    Add-BuildLog ('Preflight: no running process, output file writable: ' + $target)
    Write-StageResult $true (Get-StageElapsed $script:Stage2Clock) '无运行中进程，输出文件可写'
    return 0
}

function Write-PublishBegin {
    Write-StageHeader 3 '发布（dotnet publish）'
    Write-Host ('      配置: {0} / {1} / {2}' -f $script:Config, $script:Rid, $(if ($script:Mode -eq 'true') { '自包含单文件' } else { '框架依赖单文件' })) -ForegroundColor Gray
    Write-Host '      执行中: 完整编译输出写入日志，终端仅显示结果摘要 ...' -ForegroundColor DarkGray
    Add-BuildLog ('===== [3/3] dotnet publish {0} / {1} / self-contained={2} 开始 {3} =====' -f $script:Config, $script:Rid, $script:Mode, (Get-Date).ToString('yyyy-MM-dd HH:mm:ss'))
}

function Get-PublishDiagnosis {
    $log = $script:Log
    $content = ''
    if (Test-Path -LiteralPath $log) { $content = [System.IO.File]::ReadAllText($log) }
    if ($content.Contains('error NU')) {
        return @('NuGet 包还原失败', '检查 NuGet 源与网络连接后重跑 build.bat')
    }
    if ($content.Contains(': error CS') -or $content.Contains('error AVLN')) {
        return @('C# 或 XAML 编译错误', '按下方错误行修复源码后重跑 build.bat')
    }
    if ($content.Contains('UnauthorizedAccessException') -or $content.Contains('being used by another process')) {
        return @('输出文件被占用或无写入权限', '运行 stop.bat 关闭程序后重跑 build.bat；若仍失败请检查杀毒软件或目录权限')
    }
    if ($content.Contains('error MSB')) {
        return @('MSBuild 任务执行失败', '按下方错误行与日志定位具体任务后重跑 build.bat')
    }
    if ($content.Contains('NETSDK_') -or $content.Contains('未找到 dotnet')) {
        return @('未找到可用的 .NET 10 SDK', '安装 .NET 10 SDK 并确保 dotnet 在 PATH 中，然后重跑 build.bat')
    }
    return @(('dotnet publish 退出码 {0}（详见日志）' -f $script:ExitCode), '查看详细日志中的错误行，修复后重跑 build.bat')
}

function Invoke-Prepare {
    Add-BuildLog ('TIMING prepare-entry clock=' + (Get-Date).ToString('HH:mm:ss.ff') + ' start=' + $script:StartClock + ' stage1=' + $script:Stage1Clock)
    Write-Banner
    $result = Invoke-Normalize
    if ($result -ne 0) {
        Flush-BuildLog
        return $result
    }
    Add-BuildLog ('TIMING stage1-done clock=' + (Get-Date).ToString('HH:mm:ss.ff'))
    $script:Stage2Clock = (Get-Date).ToString('HH:mm:ss.ff')
    $result = Invoke-Preflight
    if ($result -ne 0) {
        Flush-BuildLog
        return $result
    }
    Add-BuildLog ('TIMING stage2-done clock=' + (Get-Date).ToString('HH:mm:ss.ff'))
    $script:StageClock = (Get-Date).ToString('HH:mm:ss.ff')
    Write-PublishBegin
    Add-BuildLog ('TIMING publish-begin-done clock=' + (Get-Date).ToString('HH:mm:ss.ff'))
    Flush-BuildLog
    return 0
}

function Write-PublishResult {
    $seconds = (Get-ClockSeconds $script:PublishEnd) - (Get-ClockSeconds $script:PublishStart)
    if ($seconds -lt 0) { $seconds += 86400.0 }
    $seconds = [Math]::Max(0.0, $seconds)
    Add-BuildLog ('===== dotnet publish 结束 {0} =====' -f (Get-Date).ToString('yyyy-MM-dd HH:mm:ss'))
    $entryClock = (Get-Date).ToString('HH:mm:ss.ff')
    Add-BuildLog ('TIMING publish-ok-entry clock=' + $entryClock + ' start=' + $script:StartClock + ' stage3=' + $script:StageClock + ' publishStart=' + $script:PublishStart + ' publishEnd=' + $script:PublishEnd)
    Flush-BuildLog
    $nowStr = (Get-Date).ToString('HH:mm:ss.ff')
    $nowSeconds = Get-ClockSeconds $nowStr
    Add-BuildLog ('TIMING now=' + $nowStr + ' secNow=' + $nowSeconds + ' secStart=' + (Get-ClockSeconds $script:StartClock) + ' secStage3=' + (Get-ClockSeconds $script:StageClock))
    Flush-BuildLog
    $stageSeconds = $nowSeconds - (Get-ClockSeconds $script:StageClock)
    if ($stageSeconds -lt 0) { $stageSeconds += 86400.0 }
    $totalSeconds = $nowSeconds - (Get-ClockSeconds $script:StartClock)
    if ($totalSeconds -lt 0) { $totalSeconds += 86400.0 }
    if ($script:ExitCode -eq 0) {
        Write-StageResult $true $stageSeconds '单文件已生成，调试符号已清理'
        Write-SuccessFooter $seconds $totalSeconds
        exit 0
    }
    Write-StageResult $false $stageSeconds ('dotnet publish 退出码 {0}' -f $script:ExitCode)
    $diag = Get-PublishDiagnosis
    $errors = @(Get-ErrorLines $script:Log 8)
    Write-Advice $diag[0] $diag[1]
    if ($errors.Count -gt 0) {
        Write-Host '      关键错误（摘自日志）:' -ForegroundColor Red
        foreach ($line in $errors) { Write-Host ('        {0}' -f $line) -ForegroundColor Gray }
    }
    Write-FailureFooter '发布（dotnet publish）' ('{0}（退出码 {1}）' -f $diag[0], $script:ExitCode) $diag[1]
    exit 1
}

function Write-StageFailure {
    $reason = ''
    $next = ''
    $stageName = $script:Stage
    if ($script:Stage -eq 'Encoding') {
        $stageName = '编码归一化'
        $reason = '源文件包含 U+FFFD 替换字符，编码已损坏'
        $next = '按日志中的 ENCODING-BROKEN 行修复文件编码后重跑 build.bat'
    } elseif ($script:Stage -eq 'Preflight') {
        $stageName = '占用预检'
        $reason = 'TabTaskExplorer.exe 正在运行或输出文件被占用'
        $next = '运行 stop.bat 或退出程序后重跑 build.bat'
    } else {
        $stageName = $script:Stage
        $reason = '该阶段执行失败'
        $next = '查看详细日志后重跑 build.bat'
    }
    Flush-BuildLog
    Write-FailureFooter $stageName $reason $next
    exit 1
}

switch ($Step) {
    'prepare' { exit (Invoke-Prepare) }
    'publish-ok' { Write-PublishResult }
    'publish-fail' { Write-PublishResult }
    'stage-fail' { Write-StageFailure }
}
