[CmdletBinding()]
param(
    [string]$TemplatePath = (Join-Path $PSScriptRoot 'AmtPtpDevice.inf.in'),
    [string]$OutputDir = (Join-Path $PSScriptRoot 'result'),
    [switch]$ValidateOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-DriverVer {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Content,
        [Parameter(Mandatory = $true)]
        [string]$SourceLabel
    )

    $driverVerMatches = [regex]::Matches($Content, '(?m)^[ \t]*DriverVer[ \t]*=[ \t]*(.+?)[ \t]*\r?$')
    if ($driverVerMatches.Count -ne 1) {
        throw "$SourceLabel must contain exactly one DriverVer entry (found $($driverVerMatches.Count))."
    }

    $driverVer = $driverVerMatches[0].Groups[1].Value.Trim()
    if (-not [regex]::IsMatch($driverVer, '^\d{1,2}/\d{1,2}/\d{4},\d+\.\d+\.\d+\.\d+$')) {
        throw "$SourceLabel has invalid DriverVer format: '$driverVer'."
    }

    return $driverVer
}

try {
    $resolvedTemplate = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($TemplatePath)
    $resolvedOutputDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)

    if (-not [System.IO.File]::Exists($resolvedTemplate)) {
        throw "INF template not found: $resolvedTemplate"
    }

    $templateContent = [System.IO.File]::ReadAllText($resolvedTemplate)
    if ($templateContent.IndexOf('@ARCH@', [System.StringComparison]::Ordinal) -lt 0) {
        throw "INF template '$resolvedTemplate' does not contain any '@ARCH@' placeholder."
    }

    $templateDriverVer = Get-DriverVer -Content $templateContent -SourceLabel $resolvedTemplate
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)

    $targets = @(
        @{ Folder = 'AMD64'; Arch = 'NTamd64'; OtherArch = 'NTARM64' },
        @{ Folder = 'ARM64'; Arch = 'NTARM64'; OtherArch = 'NTamd64' }
    )

    $generatedPaths = @()
    $validatedDriverVers = @{}

    foreach ($target in $targets) {
        $archDir = Join-Path $resolvedOutputDir $target.Folder
        $outPath = Join-Path $archDir 'AmtPtpDevice.inf'

        if (-not $ValidateOnly) {
            [void][System.IO.Directory]::CreateDirectory($archDir)
            $expanded = $templateContent.Replace('@ARCH@', $target.Arch)
            [System.IO.File]::WriteAllText($outPath, $expanded, $utf8NoBom)
        }

        if (-not [System.IO.File]::Exists($outPath)) {
            throw "Generated INF file not found: $outPath"
        }

        $content = [System.IO.File]::ReadAllText($outPath)

        # 1. Verify no unexpanded template tokens remain.
        $tokenMatches = [regex]::Matches($content, '@[A-Za-z0-9_]+@')
        if ($tokenMatches.Count -gt 0) {
            $tokens = ($tokenMatches | ForEach-Object { $_.Value } | Select-Object -Unique) -join ', '
            throw "$outPath contains unexpanded template token(s): $tokens"
        }

        # 2. Verify expected architecture sections are present and no other architecture leaks in.
        $escapedArch = [regex]::Escape($target.Arch)
        $manufacturerPattern = '(?m)^%ManufacturerName%=Standard,{0}\.10\.0\.\.\.17134\r?$' -f $escapedArch
        $modelsPattern = '(?m)^\[Standard\.{0}\.10\.0\.\.\.17134\]\r?$' -f $escapedArch

        if ([regex]::Matches($content, $manufacturerPattern).Count -ne 1) {
            throw "$outPath is missing expected [Manufacturer] entry for '$($target.Arch)'."
        }
        if ([regex]::Matches($content, $modelsPattern).Count -ne 1) {
            throw "$outPath is missing expected [Standard.$($target.Arch).10.0...17134] section."
        }
        $otherArchPattern = '\b{0}\b' -f [regex]::Escape($target.OtherArch)
        if ([regex]::IsMatch($content, $otherArchPattern, [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)) {
            throw "$outPath unexpectedly references '$($target.OtherArch)'."
        }

        # 3. Verify DriverVer matches the template.
        $fileDriverVer = Get-DriverVer -Content $content -SourceLabel $outPath
        if ($fileDriverVer -ne $templateDriverVer) {
            throw "$outPath DriverVer '$fileDriverVer' does not match template DriverVer '$templateDriverVer'."
        }

        $validatedDriverVers[$target.Folder] = $fileDriverVer
        $generatedPaths += $outPath
    }

    if ($validatedDriverVers['AMD64'] -ne $validatedDriverVers['ARM64']) {
        throw "DriverVer mismatch between AMD64 ('$($validatedDriverVers['AMD64'])') and ARM64 ('$($validatedDriverVers['ARM64'])')."
    }

    $action = if ($ValidateOnly) { 'Validated' } else { 'Generated and validated' }
    Write-Output "$action INF files (DriverVer = $templateDriverVer):"
    foreach ($path in $generatedPaths) {
        Write-Output "  $path"
    }
    exit 0
}
catch {
    [Console]::Error.WriteLine("ERROR: $($_.Exception.Message)")
    exit 1
}
