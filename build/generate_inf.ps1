[CmdletBinding()]
param(
    [string]$TemplatePath = '',
    [string]$OutputDir = '',
    [switch]$ValidateOnly,
    [switch]$Flat
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Normalize-LineEndings {
    param(
        [Parameter(Mandatory = $true)]
        [AllowEmptyString()]
        [string]$Text
    )

    return $Text.Replace("`r`n", "`n").Replace("`r", "`n")
}

function Find-FirstDifferingLine {
    param(
        [Parameter(Mandatory = $true)]
        [AllowEmptyString()]
        [string]$Actual,
        [Parameter(Mandatory = $true)]
        [AllowEmptyString()]
        [string]$Expected
    )

    $actualLines = $Actual.Split([char]"`n")
    $expectedLines = $Expected.Split([char]"`n")
    $minCount = [Math]::Min($actualLines.Length, $expectedLines.Length)

    for ($i = 0; $i -lt $minCount; $i++) {
        if (-not [string]::Equals($actualLines[$i], $expectedLines[$i], [System.StringComparison]::Ordinal)) {
            return ($i + 1)
        }
    }

    if ($actualLines.Length -ne $expectedLines.Length) {
        return ($minCount + 1)
    }

    return 0
}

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
    $scriptRoot = if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) {
        $PSScriptRoot
    }
    elseif (-not [string]::IsNullOrWhiteSpace($PSCommandPath)) {
        Split-Path -Parent $PSCommandPath
    }
    else {
        Split-Path -Parent $MyInvocation.MyCommand.Path
    }

    if ([string]::IsNullOrWhiteSpace($TemplatePath)) {
        $TemplatePath = Join-Path $scriptRoot 'AmtPtpDevice.inf.in'
    }

    if ([string]::IsNullOrWhiteSpace($OutputDir)) {
        $OutputDir = if ($Flat) { $scriptRoot } else { Join-Path $scriptRoot 'result' }
    }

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
        @{ Folder = 'AMD64'; FlatName = 'AmtPtpDevice_AMD64.inf'; Arch = 'NTamd64'; OtherArch = 'NTARM64' },
        @{ Folder = 'ARM64'; FlatName = 'AmtPtpDevice_ARM64.inf'; Arch = 'NTARM64'; OtherArch = 'NTamd64' }
    )

    $generatedPaths = @()
    $validatedDriverVers = @{}

    foreach ($target in $targets) {
        if ($Flat) {
            $outDir = $resolvedOutputDir
            $outPath = Join-Path $resolvedOutputDir $target.FlatName
        }
        else {
            $outDir = Join-Path $resolvedOutputDir $target.Folder
            $outPath = Join-Path $outDir 'AmtPtpDevice.inf'
        }

        $expected = $templateContent.Replace('@ARCH@', $target.Arch)

        if (-not $ValidateOnly) {
            [void][System.IO.Directory]::CreateDirectory($outDir)
            [System.IO.File]::WriteAllText($outPath, $expected, $utf8NoBom)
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

        # 4. Verify generated contents match the template expansion (allowing line-ending differences).
        $normalizedActual = Normalize-LineEndings -Text $content
        $normalizedExpected = Normalize-LineEndings -Text $expected
        if (-not [string]::Equals($normalizedActual, $normalizedExpected, [System.StringComparison]::Ordinal)) {
            $diffLine = Find-FirstDifferingLine -Actual $normalizedActual -Expected $normalizedExpected
            throw "$outPath does not match expected expansion of '$resolvedTemplate' for $($target.Arch) (first difference at line $diffLine)."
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
