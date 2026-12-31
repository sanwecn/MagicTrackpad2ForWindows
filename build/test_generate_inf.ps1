[CmdletBinding()]
param(
    [string]$PowerShellExe = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Resolve-PowerShellExecutable {
    param(
        [string]$ExplicitPath
    )

    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath)) {
        return $ExplicitPath
    }

    $isDesktop = $PSVersionTable.ContainsKey('PSEdition') -and ($PSVersionTable['PSEdition'] -eq 'Desktop')
    $candidates = @()
    if ($isDesktop) {
        $candidates += (Join-Path $PSHOME 'powershell.exe')
        $cmd = Get-Command powershell -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($null -ne $cmd) { $candidates += $cmd.Source }
    }
    else {
        $candidates += (Join-Path $PSHOME 'pwsh.exe')
        $candidates += (Join-Path $PSHOME 'pwsh')
        $cmd = Get-Command pwsh -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($null -ne $cmd) { $candidates += $cmd.Source }
    }

    foreach ($candidate in $candidates) {
        if (-not [string]::IsNullOrWhiteSpace($candidate) -and [System.IO.File]::Exists($candidate)) {
            return $candidate
        }
    }

    return [System.Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
}

$scriptRoot = if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) {
    $PSScriptRoot
}
elseif (-not [string]::IsNullOrWhiteSpace($PSCommandPath)) {
    Split-Path -Parent $PSCommandPath
}
else {
    Split-Path -Parent $MyInvocation.MyCommand.Path
}

$generatorPath = Join-Path $scriptRoot 'generate_inf.ps1'
$psExe = Resolve-PowerShellExecutable -ExplicitPath $PowerShellExe
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

Write-Output "Running INF generator tests with: $psExe"

function Invoke-Generator {
    param(
        [string[]]$Arguments
    )

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $psExe
    $quotedArgs = @(
        '-NoProfile',
        '-ExecutionPolicy', 'Bypass',
        '-File', ('"{0}"' -f $generatorPath)
    )
    foreach ($arg in $Arguments) {
        if ($arg -match '[\s"]') {
            $quotedArgs += ('"{0}"' -f $arg.Replace('"', '\"'))
        }
        else {
            $quotedArgs += $arg
        }
    }
    $psi.Arguments = $quotedArgs -join ' '
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    [void]$proc.Start()
    $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
    $stderrTask = $proc.StandardError.ReadToEndAsync()
    $proc.WaitForExit()

    return [PSCustomObject]@{
        ExitCode = $proc.ExitCode
        StdOut   = $stdoutTask.GetAwaiter().GetResult()
        StdErr   = $stderrTask.GetAwaiter().GetResult()
    }
}

function Assert-True {
    param(
        [Parameter(Mandatory = $true)]
        [bool]$Condition,
        [Parameter(Mandatory = $true)]
        [string]$Message
    )

    if (-not $Condition) {
        throw "ASSERTION FAILED: $Message"
    }
}

$tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("amtptp-inf-test-" + [System.Guid]::NewGuid().ToString('N'))
$nestedDir = Join-Path $tempRoot 'nested'
$flatDir = Join-Path $tempRoot 'flat'

try {
    [void][System.IO.Directory]::CreateDirectory($nestedDir)
    [void][System.IO.Directory]::CreateDirectory($flatDir)

    # 1. Clean generation into nested layout (AMD64/AmtPtpDevice.inf, ARM64/AmtPtpDevice.inf)
    $res = Invoke-Generator -Arguments @('-OutputDir', $nestedDir)
    Assert-True ($res.ExitCode -eq 0) "Clean generation failed (exit $($res.ExitCode)): $($res.StdErr)"
    $amd64Path = Join-Path (Join-Path $nestedDir 'AMD64') 'AmtPtpDevice.inf'
    $arm64Path = Join-Path (Join-Path $nestedDir 'ARM64') 'AmtPtpDevice.inf'
    Assert-True ([System.IO.File]::Exists($amd64Path)) "Expected generated file: $amd64Path"
    Assert-True ([System.IO.File]::Exists($arm64Path)) "Expected generated file: $arm64Path"
    Write-Output '[PASS] Clean generation produced AMD64 and ARM64 INF files'

    # 2. Clean -ValidateOnly passes
    $res = Invoke-Generator -Arguments @('-OutputDir', $nestedDir, '-ValidateOnly')
    Assert-True ($res.ExitCode -eq 0) "Clean -ValidateOnly failed (exit $($res.ExitCode)): $($res.StdErr)"
    Assert-True ($res.StdOut -match 'Validated INF files') "Expected 'Validated INF files' in stdout, got: $($res.StdOut)"
    Write-Output '[PASS] Clean -ValidateOnly exited 0'

    # 3. Line-ending differences (CRLF vs LF) are allowed by -ValidateOnly
    $originalAmd64 = [System.IO.File]::ReadAllText($amd64Path)
    $crlfAmd64 = $originalAmd64.Replace("`r`n", "`n").Replace("`n", "`r`n")
    [System.IO.File]::WriteAllText($amd64Path, $crlfAmd64, $utf8NoBom)
    $res = Invoke-Generator -Arguments @('-OutputDir', $nestedDir, '-ValidateOnly')
    Assert-True ($res.ExitCode -eq 0) "CRLF -ValidateOnly should pass (exit $($res.ExitCode)): $($res.StdErr)"
    [System.IO.File]::WriteAllText($amd64Path, $originalAmd64, $utf8NoBom)
    Write-Output '[PASS] -ValidateOnly allows CRLF/LF line-ending differences'

    # 4. Negative case: changing 0324 to FFFF in just the generated AMD64 file must fail -ValidateOnly
    $mutatedAmd64 = $originalAmd64.Replace('0324', 'FFFF')
    Assert-True ($mutatedAmd64 -ne $originalAmd64) "Test setup failed: expected '0324' in generated AMD64 INF"
    [System.IO.File]::WriteAllText($amd64Path, $mutatedAmd64, $utf8NoBom)
    $res = Invoke-Generator -Arguments @('-OutputDir', $nestedDir, '-ValidateOnly')
    Assert-True ($res.ExitCode -ne 0) "Expected -ValidateOnly to fail after mutating 0324 to FFFF in AMD64 INF, but exited 0: $($res.StdOut)"
    Assert-True ($res.StdErr -match 'does not match expected expansion') "Expected expansion mismatch error on stderr, got: $($res.StdErr)"
    Write-Output '[PASS] Negative case: mutating 0324 -> FFFF in AMD64 INF fails -ValidateOnly'

    # 5. Checked-in flat INF files (build/AmtPtpDevice_AMD64.inf and build/AmtPtpDevice_ARM64.inf) match template
    $res = Invoke-Generator -Arguments @('-Flat', '-ValidateOnly')
    Assert-True ($res.ExitCode -eq 0) "Checked-in -Flat -ValidateOnly failed (exit $($res.ExitCode)): $($res.StdErr)"
    Write-Output '[PASS] Checked-in build/AmtPtpDevice_{AMD64,ARM64}.inf match template'

    # 6. Negative case on -Flat layout
    $res = Invoke-Generator -Arguments @('-Flat', '-OutputDir', $flatDir)
    Assert-True ($res.ExitCode -eq 0) "Flat generation failed (exit $($res.ExitCode)): $($res.StdErr)"
    $flatAmd64Path = Join-Path $flatDir 'AmtPtpDevice_AMD64.inf'
    $flatContent = [System.IO.File]::ReadAllText($flatAmd64Path)
    [System.IO.File]::WriteAllText($flatAmd64Path, $flatContent.Replace('0324', 'FFFF'), $utf8NoBom)
    $res = Invoke-Generator -Arguments @('-Flat', '-OutputDir', $flatDir, '-ValidateOnly')
    Assert-True ($res.ExitCode -ne 0) "Expected -Flat -ValidateOnly to fail after mutating 0324 to FFFF, but exited 0"
    Write-Output '[PASS] Negative case: mutating 0324 -> FFFF in flat AMD64 INF fails -Flat -ValidateOnly'

    Write-Output 'All INF generation and validation tests passed.'
    exit 0
}
catch {
    [Console]::Error.WriteLine("ERROR: $($_.Exception.Message)")
    exit 1
}
finally {
    if ([System.IO.Directory]::Exists($tempRoot)) {
        [System.IO.Directory]::Delete($tempRoot, $true)
    }
}
