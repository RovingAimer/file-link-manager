# Run with PowerShell 7 on Windows. No real executable, elevation or result files are used.
$ErrorActionPreference = 'Stop'
$doc = Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\src\FileLinkManager.App\Cli\SKILL.md') -Raw -Encoding utf8
$body = [regex]::Match($doc, '(?ms)^function Invoke-FileLinkManager\(.*?^\}').Value
$role = '$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)'
$launch = '[Diagnostics.Process]::Start($start)'
if (!$body.Contains($role) -or $body.Split($launch, [StringSplitOptions]::None).Count -ne 2) {
    throw 'Expected one launcher and the administrator check.'
}

# Substitute only the caller token and the OS boundary. A cancellation must never trigger a retry.
$fakeStart = @(
    '$attempts.Add($start)'
    'if ($callerIsAdmin) { throw ''Direct launch observed.'' }'
    'throw [ComponentModel.Win32Exception]::new(1223)'
) -join [Environment]::NewLine
$testCode = $body.Replace($role, '$callerIsAdmin').Replace('$p = ' + $launch, $fakeStart)
if ($testCode.Contains($launch)) { throw 'Refusing to exercise a real launcher.' }
. ([scriptblock]::Create($testCode))
$exe = 'X:\Fixture App\FileLinkManager.App.exe'
foreach ($callerIsAdmin in @($false, $true)) {
    $attempts = [Collections.Generic.List[Diagnostics.ProcessStartInfo]]::new()
    $errorText = ''
    try { Invoke-FileLinkManager @('batch','--file','X:\测试 夹具\清单.json') }
    catch { $errorText = $_.Exception.Message }
    if ($attempts.Count -ne 1) { throw "Expected exactly one launch, got $($attempts.Count)." }
    $call = $attempts[0]
    if (($call.ArgumentList -join '|') -cnotmatch '^--cli\|batch\|--file\|X:\\测试 夹具\\清单\.json\|--result-id\|[0-9a-f]{32}$') {
        throw 'The batch arguments or result ID changed.'
    }
    if ($callerIsAdmin) {
        if ($call.UseShellExecute -or $call.Verb -or $errorText -ne 'Direct launch observed.') {
            throw 'An elevated caller must launch directly.'
        }
    } elseif (!$call.UseShellExecute -or $call.Verb -ne 'runas' -or $errorText -ne 'UAC cancelled. Stop without retrying.') {
        throw 'Expected a single cancelled elevation.'
    }
    [pscustomobject]@{ Elevated = $callerIsAdmin; Starts = $attempts.Count; Verb = $call.Verb; Result = $errorText }
}
