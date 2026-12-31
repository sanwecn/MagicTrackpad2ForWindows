<#
.SYNOPSIS
    Shared build, packaging, and signing script for MagicTrackpad2ForWindows.

.DESCRIPTION
    Consolidates local maintainer builds and GitHub Actions CI builds into a single
    PowerShell script compatible with Windows PowerShell 5.1 and PowerShell 7+.

    Default mode restores NuGet packages, builds the x64 and ARM64 drivers, publishes
    the WinUI 3 Control Panel for win-x64 and win-arm64, and stages all artifacts in
    the output directory (default: <repo-root>\result).

    Optional switches and parameters:
      -Component               Component scope to build: All (default), Drivers, or ControlPanel.
      -Platform                Target architecture scope: All (default), x64, or ARM64.
      -Version                 Control Panel SemVer version (e.g. 2.3.0). Defaults to git tag or 0.0.0-dev.
      -UpdateChannelRepository GitHub owner/repo for Control Panel update checks (default: sanwecn/MagicTrackpad2ForWindows).
      -Sign                    Sign Control Panel executables, driver binaries, and CAT files using SHA-256 digests and RFC 3161 SHA-256 timestamps.
      -CreateCabs              Generate driver CAB archive(s) (drivers_x64.cab and/or drivers_arm64.cab) for CI upload.
      -SkipRestore             Skip NuGet package restore before building drivers.
      -Win10                   Repackage a Windows 10 AMD64 release from explicit source folders.

.EXAMPLE
    .\build\build.ps1
    Builds unsigned drivers (with WDK ApiValidator enabled) and WinUI 3 Control Panel into .\result.

.EXAMPLE
    .\build\build.ps1 -CreateCabs
    Runs the CI-parity unsigned build (with WDK ApiValidator enabled) and generates CAB archives in .\result.

.EXAMPLE
    .\build\build.ps1 -Component Drivers -Platform x64 -CreateCabs
    Builds only the x64 drivers and generates result\drivers_x64.cab (as used by the parallel CI matrix).

.EXAMPLE
    .\build\build.ps1 -Component ControlPanel -Platform ARM64
    Publishes and stages only result\AmtPtpControlPanel.WinUI3-arm64.exe (as used by the parallel CI matrix).

.EXAMPLE
    .\build\build.ps1 -Sign -ControlPanelCertThumbprint <THUMBPRINT> -DriverCertThumbprint <THUMBPRINT>
    Builds and signs a full Windows 11 release into .\result.

.EXAMPLE
    .\build\build.ps1 -Win10 -Win10SourceDir C:\path\to\win10 -SignedSourceDir C:\path\to\signed -DriverCertThumbprint <THUMBPRINT>
    Repackages a signed Windows 10 AMD64 driver package with the WinUI 3 Control Panel.
#>
[CmdletBinding(DefaultParameterSetName = 'Build')]
param(
    [Parameter(ParameterSetName = 'Build')]
    [ValidateSet('All', 'Drivers', 'ControlPanel')]
    [string]$Component = 'All',

    [Parameter(ParameterSetName = 'Build')]
    [ValidateSet('All', 'x64', 'ARM64')]
    [string]$Platform = 'All',

    [Parameter(ParameterSetName = 'Build')]
    [switch]$Sign,

    [Parameter(ParameterSetName = 'Build')]
    [switch]$CreateCabs,

    [Parameter(ParameterSetName = 'Build')]
    [switch]$SkipRestore,

    [Parameter(ParameterSetName = 'Build')]
    [string]$Version,

    [Parameter(ParameterSetName = 'Build')]
    [string]$UpdateChannelRepository,

    [Parameter(ParameterSetName = 'Build')]
    [string]$ControlPanelCertThumbprint,

    [Parameter(ParameterSetName = 'Win10', Mandatory = $true)]
    [switch]$Win10,

    [Parameter(ParameterSetName = 'Win10')]
    [string]$Win10SourceDir,

    [Parameter(ParameterSetName = 'Win10')]
    [string]$SignedSourceDir,

    [Parameter(ParameterSetName = 'Build')]
    [Parameter(ParameterSetName = 'Win10')]
    [string]$DriverCertThumbprint,

    [Parameter(ParameterSetName = 'Build')]
    [Parameter(ParameterSetName = 'Win10')]
    [string]$Inf2CatPath,

    [Parameter(ParameterSetName = 'Build')]
    [Parameter(ParameterSetName = 'Win10')]
    [string]$TimestampUrl = 'http://timestamp.digicert.com',

    [Parameter(ParameterSetName = 'Build')]
    [Parameter(ParameterSetName = 'Win10')]
    [string]$OutputDir
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:LastNativeExitCode = 1

function Write-Step {
    param([Parameter(Mandatory = $true)][string]$Message)
    Write-Host "==> $Message"
}

function Invoke-NativeTool {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [string]$Description
    )

    $label = if ([string]::IsNullOrWhiteSpace($Description)) { $FilePath } else { $Description }
    Write-Host "Running: $FilePath $($Arguments -join ' ')"

    $global:LASTEXITCODE = 0
    & $FilePath @Arguments
    $exitCode = $LASTEXITCODE
    if ($null -eq $exitCode) {
        $exitCode = 0
    }
    if ($exitCode -ne 0) {
        $script:LastNativeExitCode = $exitCode
        throw "$label failed with exit code $exitCode."
    }
}

function Invoke-PowerShellScript {
    param(
        [Parameter(Mandatory = $true)][string]$ScriptPath,
        [hashtable]$NamedArguments = @{},
        [string]$Description
    )

    if (-not (Test-Path -LiteralPath $ScriptPath -PathType Leaf)) {
        throw "Required PowerShell script not found: $ScriptPath"
    }

    $label = if ([string]::IsNullOrWhiteSpace($Description)) { $ScriptPath } else { $Description }
    $argPreview = @()
    foreach ($key in ($NamedArguments.Keys | Sort-Object)) {
        $val = $NamedArguments[$key]
        if ($val -is [bool]) {
            if ($val) {
                $argPreview += "-$key"
            }
        } else {
            $argPreview += "-$key $val"
        }
    }
    Write-Host "Running: $ScriptPath $($argPreview -join ' ')"

    $global:LASTEXITCODE = 0
    & $ScriptPath @NamedArguments
    $exitCode = $LASTEXITCODE
    if ($null -eq $exitCode) {
        $exitCode = 0
    }
    if ($exitCode -ne 0) {
        $script:LastNativeExitCode = $exitCode
        throw "$label failed with exit code $exitCode."
    }
}

function Initialize-Directory {
    param([Parameter(Mandatory = $true)][string]$Path)

    if (-not (Test-Path -LiteralPath $Path -PathType Container)) {
        New-Item -ItemType Directory -Path $Path -Force | Out-Null
    }
}

function Copy-RequiredFile {
    param(
        [Parameter(Mandatory = $true)][string]$Source,
        [Parameter(Mandatory = $true)][string]$Destination
    )

    if (-not (Test-Path -LiteralPath $Source -PathType Leaf)) {
        throw "Required file not found: $Source"
    }

    $destParent = Split-Path -Path $Destination -Parent
    if (-not [string]::IsNullOrWhiteSpace($destParent)) {
        Initialize-Directory -Path $destParent
    }

    Copy-Item -LiteralPath $Source -Destination $Destination -Force -ErrorAction Stop

    if (-not (Test-Path -LiteralPath $Destination -PathType Leaf)) {
        throw "Failed to verify copied file at destination: $Destination"
    }
}

function Resolve-ToolPath {
    param(
        [Parameter(Mandatory = $true)][string]$ToolName,
        [string[]]$FallbackPatterns = @()
    )

    $cmd = Get-Command -Name $ToolName -ErrorAction SilentlyContinue
    if ($null -ne $cmd) {
        return $cmd.Source
    }

    foreach ($pattern in $FallbackPatterns) {
        $candidates = @(Get-ChildItem -Path $pattern -ErrorAction SilentlyContinue | Sort-Object FullName -Descending)
        if ($candidates.Count -gt 0) {
            return $candidates[0].FullName
        }
    }

    throw "Required tool '$ToolName' was not found on PATH or in standard installation locations."
}

function Resolve-Inf2CatPath {
    param([string]$ProvidedPath)

    $defaultPath = 'C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x86\inf2cat.exe'

    if (-not [string]::IsNullOrWhiteSpace($ProvidedPath)) {
        $trimmed = $ProvidedPath.Trim()
        if (-not (Test-Path -LiteralPath $trimmed -PathType Leaf)) {
            throw "Specified inf2cat.exe not found: $trimmed"
        }
        return (Resolve-Path -LiteralPath $trimmed).Path
    }

    $cmd = Get-Command -Name 'inf2cat.exe' -ErrorAction SilentlyContinue
    if ($null -ne $cmd) {
        return $cmd.Source
    }

    if (Test-Path -LiteralPath $defaultPath -PathType Leaf) {
        return $defaultPath
    }

    $kitMatches = @(Get-ChildItem -Path 'C:\Program Files (x86)\Windows Kits\10\bin\*\x86\inf2cat.exe' -ErrorAction SilentlyContinue | Sort-Object FullName -Descending)
    if ($kitMatches.Count -gt 0) {
        return $kitMatches[0].FullName
    }

    if ([Environment]::UserInteractive) {
        $entered = Read-Host "Please enter the full path to inf2cat.exe (defaults to $defaultPath)"
        if ([string]::IsNullOrWhiteSpace($entered)) {
            $entered = $defaultPath
        }
        $entered = $entered.Trim()
        if (-not (Test-Path -LiteralPath $entered -PathType Leaf)) {
            throw "inf2cat.exe not found at: $entered"
        }
        return (Resolve-Path -LiteralPath $entered).Path
    }

    throw "inf2cat.exe was not found. Pass -Inf2CatPath with the full path to inf2cat.exe."
}

function Resolve-Thumbprint {
    param(
        [string]$ProvidedThumbprint,
        [Parameter(Mandatory = $true)][string]$PromptMessage,
        [Parameter(Mandatory = $true)][string]$ParameterName
    )

    $value = $ProvidedThumbprint
    if ([string]::IsNullOrWhiteSpace($value)) {
        if ([Environment]::UserInteractive) {
            $value = Read-Host $PromptMessage
        } else {
            throw "Missing required parameter -$ParameterName in non-interactive mode."
        }
    }

    if ([string]::IsNullOrWhiteSpace($value)) {
        throw "Certificate thumbprint for -$ParameterName cannot be empty."
    }

    return $value.Trim()
}

function Invoke-SignFile {
    param(
        [Parameter(Mandatory = $true)][string]$SignToolPath,
        [Parameter(Mandatory = $true)][string]$Thumbprint,
        [Parameter(Mandatory = $true)][string]$TimestampServer,
        [Parameter(Mandatory = $true)][string]$FilePath
    )

    if (-not (Test-Path -LiteralPath $FilePath -PathType Leaf)) {
        throw "Cannot sign missing file: $FilePath"
    }

    Invoke-NativeTool -FilePath $SignToolPath -Arguments @(
        'sign',
        '/v',
        '/fd', 'sha256',
        '/sha1', $Thumbprint,
        '/tr', $TimestampServer,
        '/td', 'sha256',
        $FilePath
    ) -Description "signtool sign $FilePath"
}

function Invoke-CreateDriverCab {
    param(
        [Parameter(Mandatory = $true)][string]$MakeCabPath,
        [Parameter(Mandatory = $true)][string]$CabFileName,
        [Parameter(Mandatory = $true)][string]$DestinationSubDir,
        [Parameter(Mandatory = $true)][string]$InfPath,
        [Parameter(Mandatory = $true)][string]$DllPath,
        [Parameter(Mandatory = $true)][string]$SysPath,
        [Parameter(Mandatory = $true)][string]$DllPdbPath,
        [Parameter(Mandatory = $true)][string]$SysPdbPath,
        [Parameter(Mandatory = $true)][string]$OutputDirectory
    )

    foreach ($requiredPath in @($InfPath, $DllPath, $SysPath, $DllPdbPath, $SysPdbPath)) {
        if (-not (Test-Path -LiteralPath $requiredPath -PathType Leaf)) {
            throw "Cannot create $CabFileName because required file is missing: $requiredPath"
        }
    }

    $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("mt2fw-cab-" + [System.Guid]::NewGuid().ToString('N'))
    Initialize-Directory -Path $tempRoot

    try {
        $ddfPath = Join-Path $tempRoot "$CabFileName.ddf"
        $ddfLines = @(
            '.OPTION EXPLICIT'
            '.Set CabinetFileCountThreshold=0'
            '.Set FolderFileCountThreshold=0'
            '.Set FolderSizeThreshold=0'
            '.Set MaxCabinetSize=0'
            '.Set MaxDiskFileCount=0'
            '.Set MaxDiskSize=0'
            '.Set CompressionType=MSZIP'
            '.Set Cabinet=on'
            '.Set Compress=on'
            '.Set DiskDirectoryTemplate=disk1'
            ".Set CabinetNameTemplate=$CabFileName"
            ".Set DestinationDir=$DestinationSubDir"
            "`"$InfPath`" `"AmtPtpDevice.inf`""
            "`"$DllPath`""
            "`"$SysPath`""
            "`"$DllPdbPath`""
            "`"$SysPdbPath`""
        )

        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllLines($ddfPath, $ddfLines, $utf8NoBom)

        Push-Location -LiteralPath $tempRoot
        try {
            Invoke-NativeTool -FilePath $MakeCabPath -Arguments @('/F', $ddfPath) -Description "makecab $CabFileName"
        } finally {
            Pop-Location
        }

        $generatedCab = Join-Path (Join-Path $tempRoot 'disk1') $CabFileName
        $destinationCab = Join-Path $OutputDirectory $CabFileName
        Copy-RequiredFile -Source $generatedCab -Destination $destinationCab
    } finally {
        if (Test-Path -LiteralPath $tempRoot) {
            Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

function Test-PathsOverlap {
    param(
        [Parameter(Mandatory = $true)][string]$ParentPath,
        [Parameter(Mandatory = $true)][string]$ChildPath
    )

    $fullParent = [System.IO.Path]::GetFullPath($ParentPath).TrimEnd('\', '/')
    $fullChild = [System.IO.Path]::GetFullPath($ChildPath).TrimEnd('\', '/')

    if ($fullParent.Equals($fullChild, [System.StringComparison]::OrdinalIgnoreCase)) {
        return $true
    }

    $prefix = $fullParent + [System.IO.Path]::DirectorySeparatorChar
    return $fullChild.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)
}

function Test-IsFilesystemRoot {
    param([Parameter(Mandatory = $true)][string]$Path)

    $fullPath = [System.IO.Path]::GetFullPath($Path)
    $normalized = $fullPath.TrimEnd('\', '/')
    $root = [System.IO.Path]::GetPathRoot($fullPath)
    if ($null -eq $root) {
        return $false
    }

    $normalizedRoot = $root.TrimEnd('\', '/')
    return ([string]::IsNullOrEmpty($normalized) -or $normalized.Equals($normalizedRoot, [System.StringComparison]::OrdinalIgnoreCase))
}

function Resolve-OutputDirectoryPath {
    param(
        [string]$ProvidedPath,
        [Parameter(Mandatory = $true)][string]$RepoRoot
    )

    if ([string]::IsNullOrWhiteSpace($ProvidedPath)) {
        return (Join-Path $RepoRoot 'result')
    }

    $unresolved = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ProvidedPath.Trim())
    return [System.IO.Path]::GetFullPath($unresolved)
}

function Assert-SafeOutputDirectory {
    param(
        [Parameter(Mandatory = $true)][string]$OutputPath,
        [Parameter(Mandatory = $true)][string]$RepoRoot
    )

    if (Test-Path -LiteralPath $OutputPath -PathType Leaf) {
        throw "Output directory '$OutputPath' points to an existing file. Specify a directory path."
    }

    $candidatePaths = New-Object System.Collections.Generic.List[string]
    $candidatePaths.Add([System.IO.Path]::GetFullPath($OutputPath))

    if (Test-Path -LiteralPath $OutputPath) {
        $item = Get-Item -LiteralPath $OutputPath -Force
        if ($null -ne $item.PSObject.Properties['Target'] -and $null -ne $item.Target) {
            $parentDir = Split-Path -Path $OutputPath -Parent
            foreach ($targetEntry in @($item.Target)) {
                if (-not [string]::IsNullOrWhiteSpace($targetEntry)) {
                    $resolvedTarget = if ([System.IO.Path]::IsPathRooted($targetEntry)) {
                        [System.IO.Path]::GetFullPath($targetEntry)
                    } elseif (-not [string]::IsNullOrWhiteSpace($parentDir)) {
                        [System.IO.Path]::GetFullPath((Join-Path $parentDir $targetEntry))
                    } else {
                        [System.IO.Path]::GetFullPath($targetEntry)
                    }
                    $candidatePaths.Add($resolvedTarget)
                }
            }
        }
    }

    $protectedRepoDirs = @(
        '.git',
        '.github',
        'AmtPtpControlPanel',
        'AmtPtpControlPanel.WinUI3',
        'AmtPtpControlPanel.WinUI3.Tests',
        'AmtPtpDeviceUsbUm',
        'AmtPtpHidFilter',
        'assets',
        'build',
        'common',
        'packages',
        'tests',
        'tools'
    )

    foreach ($candidate in $candidatePaths) {
        if (Test-IsFilesystemRoot -Path $candidate) {
            throw "Refusing to use filesystem or drive root as -OutputDir: '$OutputPath'."
        }

        if (Test-PathsOverlap -ParentPath $candidate -ChildPath $RepoRoot) {
            throw "Refusing to use the repository root or an ancestor directory as -OutputDir: '$OutputPath'."
        }

        foreach ($protectedName in $protectedRepoDirs) {
            $protectedPath = Join-Path $RepoRoot $protectedName
            if ((Test-PathsOverlap -ParentPath $protectedPath -ChildPath $candidate) -or
                (Test-PathsOverlap -ParentPath $candidate -ChildPath $protectedPath)) {
                throw "Refusing to use protected repository directory '$protectedName' as -OutputDir: '$OutputPath'."
            }
        }
    }
}

function New-OwnedStagingDirectory {
    param([string]$Prefix = 'mt2fw-stage-')

    $stagingRoot = Join-Path ([System.IO.Path]::GetTempPath()) ($Prefix + [System.Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $stagingRoot -Force | Out-Null
    return (Resolve-Path -LiteralPath $stagingRoot).Path
}

function Resolve-ControlPanelVersion {
    param(
        [string]$ProvidedVersion,
        [Parameter(Mandatory = $true)][string]$RepoRoot
    )

    $rawVersion = $ProvidedVersion
    if ([string]::IsNullOrWhiteSpace($rawVersion) -and
        -not [string]::IsNullOrWhiteSpace($env:GITHUB_REF) -and
        $env:GITHUB_REF.StartsWith('refs/tags/', [System.StringComparison]::Ordinal)) {
        $rawVersion = $env:GITHUB_REF.Substring('refs/tags/'.Length)
    }

    if ([string]::IsNullOrWhiteSpace($rawVersion)) {
        $gitCmd = Get-Command -Name 'git' -ErrorAction SilentlyContinue
        if ($null -ne $gitCmd) {
            $prevErrorAction = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                $global:LASTEXITCODE = 0
                $gitTag = & $gitCmd.Source -C $RepoRoot describe --tags --exact-match 2>$null
                if ($LASTEXITCODE -eq 0 -and $null -ne $gitTag) {
                    $firstTag = [string]($gitTag | Select-Object -First 1)
                    if (-not [string]::IsNullOrWhiteSpace($firstTag)) {
                        $rawVersion = $firstTag.Trim()
                    }
                }
            } finally {
                $ErrorActionPreference = $prevErrorAction
            }
        }
    }

    if ($null -eq $rawVersion) {
        $rawVersion = ''
    }
    $appVersion = $rawVersion.Trim()
    if ($appVersion.StartsWith('v', [System.StringComparison]::Ordinal) -or
        $appVersion.StartsWith('V', [System.StringComparison]::Ordinal)) {
        $appVersion = $appVersion.Substring(1)
    }
    if ([string]::IsNullOrWhiteSpace($appVersion)) {
        $appVersion = '0.0.0-dev'
    }

    $semVerPattern = '^[0-9]+(\.[0-9]+){1,3}(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?(\+[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$'
    if ($appVersion -cnotmatch $semVerPattern) {
        throw "Invalid version '$appVersion'. Expected SemVer format such as 2.3.0 or 2.3.0-beta.1."
    }

    $coreVersion = ($appVersion -split '[-+]', 2)[0]
    $parts = $coreVersion.Split('.')
    $vMaj = $parts[0]
    $vMin = if ($parts.Length -ge 2) { $parts[1] } else { '0' }
    $vPat = if ($parts.Length -ge 3) { $parts[2] } else { '0' }
    $vRev = if ($parts.Length -ge 4) { $parts[3] } else { '0' }
    $numericVersion = "$vMaj.$vMin.$vPat.$vRev"

    return @{
        AppVersion     = $appVersion
        NumericVersion = $numericVersion
    }
}

function Resolve-UpdateChannelRepository {
    param([string]$ProvidedRepository)

    $channel = if ([string]::IsNullOrWhiteSpace($ProvidedRepository)) {
        'sanwecn/MagicTrackpad2ForWindows'
    } else {
        $ProvidedRepository.Trim()
    }

    if ($channel -cnotmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') {
        throw "Invalid release repository '$channel'. Expected 'owner/repo'."
    }

    return $channel
}

function Publish-StagedDirectory {
    param(
        [Parameter(Mandatory = $true)][string]$StagingDir,
        [Parameter(Mandatory = $true)][string]$DestinationDir
    )

    Initialize-Directory -Path $DestinationDir

    $stagingPrefix = [System.IO.Path]::GetFullPath($StagingDir).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    $stagedFiles = @(Get-ChildItem -LiteralPath $StagingDir -Recurse -File)
    foreach ($file in $stagedFiles) {
        $relativePath = $file.FullName.Substring($stagingPrefix.Length)
        $destPath = Join-Path $DestinationDir $relativePath
        Copy-RequiredFile -Source $file.FullName -Destination $destPath
    }
}

try {
    $repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
    $buildDir = Join-Path $repoRoot 'build'

    $resolvedOutputDir = Resolve-OutputDirectoryPath -ProvidedPath $OutputDir -RepoRoot $repoRoot
    Assert-SafeOutputDirectory -OutputPath $resolvedOutputDir -RepoRoot $repoRoot

    if ($Win10) {
        Write-Step 'Validating Windows 10 repackaging inputs'

        if ([string]::IsNullOrWhiteSpace($Win10SourceDir)) {
            throw 'Missing required parameter -Win10SourceDir for -Win10 mode. Provide the directory containing AMD64\AmtPtpDevice.inf and MagicTrackpad2ForWindows.cer.'
        }
        if ([string]::IsNullOrWhiteSpace($SignedSourceDir)) {
            throw 'Missing required parameter -SignedSourceDir for -Win10 mode. Provide the directory containing AmtPtpControlPanel.WinUI3-amd64.exe and signed AMD64 driver binaries.'
        }

        if (-not (Test-Path -LiteralPath $Win10SourceDir -PathType Container)) {
            throw "Windows 10 source directory does not exist: $Win10SourceDir"
        }
        if (-not (Test-Path -LiteralPath $SignedSourceDir -PathType Container)) {
            throw "Signed source directory does not exist: $SignedSourceDir"
        }

        $resolvedWin10Dir = (Resolve-Path -LiteralPath $Win10SourceDir).Path
        $resolvedSignedDir = (Resolve-Path -LiteralPath $SignedSourceDir).Path

        if ((Test-PathsOverlap -ParentPath $resolvedOutputDir -ChildPath $resolvedWin10Dir) -or
            (Test-PathsOverlap -ParentPath $resolvedWin10Dir -ChildPath $resolvedOutputDir) -or
            (Test-PathsOverlap -ParentPath $resolvedOutputDir -ChildPath $resolvedSignedDir) -or
            (Test-PathsOverlap -ParentPath $resolvedSignedDir -ChildPath $resolvedOutputDir)) {
            throw "Output directory '$resolvedOutputDir' overlaps with an input directory. Specify a distinct -OutputDir."
        }

        $win10InfSrc = Join-Path (Join-Path $resolvedWin10Dir 'AMD64') 'AmtPtpDevice.inf'
        $win10CerSrc = Join-Path $resolvedWin10Dir 'MagicTrackpad2ForWindows.cer'
        $win10CpSrc = Join-Path $resolvedSignedDir 'AmtPtpControlPanel.WinUI3-amd64.exe'
        $win10DllSrc = Join-Path (Join-Path $resolvedSignedDir 'AMD64') 'AmtPtpDeviceUsbUm.dll'
        $win10SysSrc = Join-Path (Join-Path $resolvedSignedDir 'AMD64') 'AmtPtpHidFilter.sys'

        foreach ($requiredInput in @($win10InfSrc, $win10CerSrc, $win10CpSrc, $win10DllSrc, $win10SysSrc)) {
            if (-not (Test-Path -LiteralPath $requiredInput -PathType Leaf)) {
                throw "Required Windows 10 repackaging input file not found: $requiredInput"
            }
        }

        $resolvedInf2Cat = Resolve-Inf2CatPath -ProvidedPath $Inf2CatPath
        $resolvedSignTool = Resolve-ToolPath -ToolName 'signtool.exe' -FallbackPatterns @(
            'C:\Program Files (x86)\Windows Kits\10\bin\*\x64\signtool.exe',
            'C:\Program Files (x86)\Windows Kits\10\bin\*\x86\signtool.exe'
        )
        $resolvedDriverThumbprint = Resolve-Thumbprint `
            -ProvidedThumbprint $DriverCertThumbprint `
            -PromptMessage 'Please enter the SHA1 Thumbprint for signing the driver package' `
            -ParameterName 'DriverCertThumbprint'

        $stagingDir = New-OwnedStagingDirectory
        try {
            Write-Step "Staging Windows 10 package into $stagingDir"
            $outAmd64Dir = Join-Path $stagingDir 'AMD64'
            Initialize-Directory -Path $outAmd64Dir

            Copy-RequiredFile -Source $win10InfSrc -Destination (Join-Path $outAmd64Dir 'AmtPtpDevice.inf')
            Copy-RequiredFile -Source $win10CerSrc -Destination (Join-Path $stagingDir 'MagicTrackpad2ForWindows.cer')
            Copy-RequiredFile -Source $win10CpSrc -Destination (Join-Path $stagingDir 'AmtPtpControlPanel.WinUI3-amd64.exe')
            Copy-RequiredFile -Source $win10DllSrc -Destination (Join-Path $outAmd64Dir 'AmtPtpDeviceUsbUm.dll')
            Copy-RequiredFile -Source $win10SysSrc -Destination (Join-Path $outAmd64Dir 'AmtPtpHidFilter.sys')

            Write-Step 'Generating Windows 10 AMD64 catalog'
            Invoke-NativeTool -FilePath $resolvedInf2Cat -Arguments @("/driver:$outAmd64Dir", '/os:10_X64') -Description 'inf2cat AMD64'

            $win10CatPath = Join-Path $outAmd64Dir 'AmtPtpDevice.cat'
            if (-not (Test-Path -LiteralPath $win10CatPath -PathType Leaf)) {
                throw "Expected catalog file was not created by inf2cat: $win10CatPath"
            }

            Write-Step 'Signing Windows 10 AMD64 catalog'
            Invoke-SignFile `
                -SignToolPath $resolvedSignTool `
                -Thumbprint $resolvedDriverThumbprint `
                -TimestampServer $TimestampUrl `
                -FilePath $win10CatPath

            Write-Step "Publishing Windows 10 package to $resolvedOutputDir"
            Publish-StagedDirectory -StagingDir $stagingDir -DestinationDir $resolvedOutputDir
        } finally {
            if (Test-Path -LiteralPath $stagingDir) {
                Remove-Item -LiteralPath $stagingDir -Recurse -Force -ErrorAction SilentlyContinue
            }
        }

        Write-Step "Windows 10 package succeeded: $resolvedOutputDir"
        exit 0
    }

    $buildDrivers = ($Component -eq 'All' -or $Component -eq 'Drivers')
    $buildControlPanel = ($Component -eq 'All' -or $Component -eq 'ControlPanel')
    $buildX64 = ($Platform -eq 'All' -or $Platform -eq 'x64')
    $buildArm64 = ($Platform -eq 'All' -or $Platform -eq 'ARM64')

    if ($CreateCabs -and -not $buildDrivers) {
        throw '-CreateCabs cannot be used when -Component is ControlPanel.'
    }

    # Resolve Control Panel metadata up front so invalid version/channel values fail fast.
    $controlPanelVersionInfo = $null
    $resolvedUpdateChannel = $null
    if ($buildControlPanel) {
        $controlPanelVersionInfo = Resolve-ControlPanelVersion -ProvidedVersion $Version -RepoRoot $repoRoot
        $resolvedUpdateChannel = Resolve-UpdateChannelRepository -ProvidedRepository $UpdateChannelRepository
    }

    # Resolve signing inputs up front so missing tools/thumbprints fail fast before a long build.
    $resolvedInf2Cat = $null
    $resolvedSignTool = $null
    $resolvedCpThumbprint = $null
    $resolvedDriverThumbprint = $null

    if ($Sign) {
        Write-Step 'Resolving signing tools and certificate thumbprints'
        $resolvedSignTool = Resolve-ToolPath -ToolName 'signtool.exe' -FallbackPatterns @(
            'C:\Program Files (x86)\Windows Kits\10\bin\*\x64\signtool.exe',
            'C:\Program Files (x86)\Windows Kits\10\bin\*\x86\signtool.exe'
        )
        if ($buildControlPanel) {
            $resolvedCpThumbprint = Resolve-Thumbprint `
                -ProvidedThumbprint $ControlPanelCertThumbprint `
                -PromptMessage 'Please enter the SHA1 Thumbprint for signing the Control Panel executables' `
                -ParameterName 'ControlPanelCertThumbprint'
        }
        if ($buildDrivers) {
            $resolvedInf2Cat = Resolve-Inf2CatPath -ProvidedPath $Inf2CatPath
            $resolvedDriverThumbprint = Resolve-Thumbprint `
                -ProvidedThumbprint $DriverCertThumbprint `
                -PromptMessage 'Please enter the SHA1 Thumbprint for signing the drivers' `
                -ParameterName 'DriverCertThumbprint'
        }
    }

    $usbUmProject = Join-Path (Join-Path $repoRoot 'AmtPtpDeviceUsbUm') 'MagicTrackpad2PtpDevice.vcxproj'
    $hidFilterProject = Join-Path (Join-Path $repoRoot 'AmtPtpHidFilter') 'AmtPtpHidFilter.vcxproj'
    $controlPanelProject = Join-Path (Join-Path $repoRoot 'AmtPtpControlPanel.WinUI3') 'AmtPtpControlPanel.WinUI3.csproj'
    $packagesDir = Join-Path $repoRoot 'packages'
    $generateInfScript = Join-Path $buildDir 'generate_inf.ps1'

    $generatedInfDir = $null
    try {
        if ($buildDrivers) {
            Write-Step 'Validating checked-in flat INF files and generating per-architecture INF files'
            Invoke-PowerShellScript -ScriptPath $generateInfScript -NamedArguments @{ Flat = $true; ValidateOnly = $true } -Description 'generate_inf.ps1 -Flat -ValidateOnly'
            $generatedInfDir = New-OwnedStagingDirectory -Prefix 'mt2fw-inf-'
            Invoke-PowerShellScript -ScriptPath $generateInfScript -NamedArguments @{ OutputDir = $generatedInfDir } -Description 'generate_inf.ps1'

            if (-not $SkipRestore) {
                Write-Step 'Restoring NuGet packages for driver projects'
                $nugetCmd = Get-Command -Name 'nuget.exe' -ErrorAction SilentlyContinue
                if ($null -eq $nugetCmd) {
                    $nugetCmd = Get-Command -Name 'nuget' -ErrorAction SilentlyContinue
                }

                if ($null -ne $nugetCmd) {
                    Invoke-NativeTool -FilePath $nugetCmd.Source -Arguments @('restore', $usbUmProject, '-PackagesDirectory', $packagesDir) -Description 'nuget restore AmtPtpDeviceUsbUm'
                    Invoke-NativeTool -FilePath $nugetCmd.Source -Arguments @('restore', $hidFilterProject, '-PackagesDirectory', $packagesDir) -Description 'nuget restore AmtPtpHidFilter'
                } elseif (Test-Path -LiteralPath $packagesDir -PathType Container) {
                    Write-Warning "nuget.exe was not found on PATH; continuing with existing packages directory at $packagesDir."
                } else {
                    throw "nuget.exe was not found on PATH and '$packagesDir' does not exist. Install nuget.exe or restore packages before building."
                }
            }

            $msbuildPath = Resolve-ToolPath -ToolName 'msbuild.exe'

            $driverBuilds = New-Object System.Collections.Generic.List[hashtable]
            if ($buildX64) {
                $driverBuilds.Add(@{ Project = $usbUmProject;     Platform = 'x64';   Label = 'AmtPtpDeviceUsbUm (x64)' })
                $driverBuilds.Add(@{ Project = $hidFilterProject; Platform = 'x64';   Label = 'AmtPtpHidFilter (x64)' })
            }
            if ($buildArm64) {
                $driverBuilds.Add(@{ Project = $usbUmProject;     Platform = 'ARM64'; Label = 'AmtPtpDeviceUsbUm (ARM64)' })
                $driverBuilds.Add(@{ Project = $hidFilterProject; Platform = 'ARM64'; Label = 'AmtPtpHidFilter (ARM64)' })
            }

            $driverPlatformLabel = if ($Platform -eq 'All') { 'x64 and ARM64' } else { $Platform }
            Write-Step "Building drivers (Release | $driverPlatformLabel)"
            foreach ($driverBuild in $driverBuilds) {
                $msbuildArgs = @(
                    $driverBuild.Project,
                    '/p:Configuration=Release',
                    "/p:Platform=$($driverBuild.Platform)"
                )
                Invoke-NativeTool -FilePath $msbuildPath -Arguments $msbuildArgs -Description "msbuild $($driverBuild.Label)"
            }
        }

        if ($buildControlPanel) {
            $dotnetPath = Resolve-ToolPath -ToolName 'dotnet.exe'

            $cpPlatformLabel = if ($Platform -eq 'All') { 'win-x64 and win-arm64' } elseif ($buildX64) { 'win-x64' } else { 'win-arm64' }
            Write-Step "Publishing WinUI 3 Control Panel ($cpPlatformLabel, version $($controlPanelVersionInfo.AppVersion), channel $resolvedUpdateChannel)"
            $publishBaseArgs = @(
                'publish',
                $controlPanelProject,
                '-c', 'Release',
                "-p:Version=$($controlPanelVersionInfo.AppVersion)",
                "-p:InformationalVersion=$($controlPanelVersionInfo.AppVersion)",
                "-p:AssemblyVersion=$($controlPanelVersionInfo.NumericVersion)",
                "-p:FileVersion=$($controlPanelVersionInfo.NumericVersion)",
                "-p:UpdateChannelRepository=$resolvedUpdateChannel"
            )
            if ($buildX64) {
                Invoke-NativeTool -FilePath $dotnetPath -Arguments ($publishBaseArgs + @('-p:PublishProfile=win-x64')) -Description 'dotnet publish win-x64'
            }
            if ($buildArm64) {
                Invoke-NativeTool -FilePath $dotnetPath -Arguments ($publishBaseArgs + @('-p:PublishProfile=win-arm64')) -Description 'dotnet publish win-arm64'
            }
        }

        $stagingDir = New-OwnedStagingDirectory
        try {
            Write-Step "Staging build outputs into $stagingDir"

            $outAmd64Dir = Join-Path $stagingDir 'AMD64'
            $outArm64Dir = Join-Path $stagingDir 'ARM64'
            $outPdbAmd64Dir = Join-Path (Join-Path $stagingDir 'pdb') 'AMD64'
            $outPdbArm64Dir = Join-Path (Join-Path $stagingDir 'pdb') 'ARM64'

            $stagedAmd64Inf = Join-Path $outAmd64Dir 'AmtPtpDevice.inf'
            $stagedArm64Inf = Join-Path $outArm64Dir 'AmtPtpDevice.inf'
            $stagedAmd64Dll = Join-Path $outAmd64Dir 'AmtPtpDeviceUsbUm.dll'
            $stagedArm64Dll = Join-Path $outArm64Dir 'AmtPtpDeviceUsbUm.dll'
            $stagedAmd64Sys = Join-Path $outAmd64Dir 'AmtPtpHidFilter.sys'
            $stagedArm64Sys = Join-Path $outArm64Dir 'AmtPtpHidFilter.sys'
            $stagedAmd64DllPdb = Join-Path $outPdbAmd64Dir 'AmtPtpDeviceUsbUm.pdb'
            $stagedArm64DllPdb = Join-Path $outPdbArm64Dir 'AmtPtpDeviceUsbUm.pdb'
            $stagedAmd64SysPdb = Join-Path $outPdbAmd64Dir 'AmtPtpHidFilter.pdb'
            $stagedArm64SysPdb = Join-Path $outPdbArm64Dir 'AmtPtpHidFilter.pdb'
            $stagedCpAmd64 = Join-Path $stagingDir 'AmtPtpControlPanel.WinUI3-amd64.exe'
            $stagedCpArm64 = Join-Path $stagingDir 'AmtPtpControlPanel.WinUI3-arm64.exe'

            if ($buildDrivers -and $buildX64) {
                Initialize-Directory -Path $outAmd64Dir
                Initialize-Directory -Path $outPdbAmd64Dir
                $usbUmX64Out = [System.IO.Path]::Combine([string[]]@($repoRoot, 'AmtPtpDeviceUsbUm', 'build', 'AmtPtpDeviceUsbUm', 'x64', 'Release'))
                $hidFilterX64Out = [System.IO.Path]::Combine([string[]]@($repoRoot, 'AmtPtpHidFilter', 'build', 'AmtPtpHidFilter', 'x64', 'Release'))
                $generatedAmd64Inf = Join-Path (Join-Path $generatedInfDir 'AMD64') 'AmtPtpDevice.inf'
                Copy-RequiredFile -Source $generatedAmd64Inf -Destination $stagedAmd64Inf
                Copy-RequiredFile -Source (Join-Path $usbUmX64Out 'AmtPtpDeviceUsbUm.dll') -Destination $stagedAmd64Dll
                Copy-RequiredFile -Source (Join-Path $hidFilterX64Out 'AmtPtpHidFilter.sys') -Destination $stagedAmd64Sys
                Copy-RequiredFile -Source (Join-Path $usbUmX64Out 'AmtPtpDeviceUsbUm.pdb') -Destination $stagedAmd64DllPdb
                Copy-RequiredFile -Source (Join-Path $hidFilterX64Out 'AmtPtpHidFilter.pdb') -Destination $stagedAmd64SysPdb
            }

            if ($buildDrivers -and $buildArm64) {
                Initialize-Directory -Path $outArm64Dir
                Initialize-Directory -Path $outPdbArm64Dir
                $usbUmArm64Out = [System.IO.Path]::Combine([string[]]@($repoRoot, 'AmtPtpDeviceUsbUm', 'build', 'AmtPtpDeviceUsbUm', 'ARM64', 'Release'))
                $hidFilterArm64Out = [System.IO.Path]::Combine([string[]]@($repoRoot, 'AmtPtpHidFilter', 'build', 'AmtPtpHidFilter', 'ARM64', 'Release'))
                $generatedArm64Inf = Join-Path (Join-Path $generatedInfDir 'ARM64') 'AmtPtpDevice.inf'
                Copy-RequiredFile -Source $generatedArm64Inf -Destination $stagedArm64Inf
                Copy-RequiredFile -Source (Join-Path $usbUmArm64Out 'AmtPtpDeviceUsbUm.dll') -Destination $stagedArm64Dll
                Copy-RequiredFile -Source (Join-Path $hidFilterArm64Out 'AmtPtpHidFilter.sys') -Destination $stagedArm64Sys
                Copy-RequiredFile -Source (Join-Path $usbUmArm64Out 'AmtPtpDeviceUsbUm.pdb') -Destination $stagedArm64DllPdb
                Copy-RequiredFile -Source (Join-Path $hidFilterArm64Out 'AmtPtpHidFilter.pdb') -Destination $stagedArm64SysPdb
            }

            if ($buildControlPanel -and $buildX64) {
                $cpX64Out = [System.IO.Path]::Combine([string[]]@($repoRoot, 'AmtPtpControlPanel.WinUI3', 'bin', 'publish', 'win-x64', 'AmtPtpControlPanel.WinUI3.exe'))
                Copy-RequiredFile -Source $cpX64Out -Destination $stagedCpAmd64
            }

            if ($buildControlPanel -and $buildArm64) {
                $cpArm64Out = [System.IO.Path]::Combine([string[]]@($repoRoot, 'AmtPtpControlPanel.WinUI3', 'bin', 'publish', 'win-arm64', 'AmtPtpControlPanel.WinUI3.exe'))
                Copy-RequiredFile -Source $cpArm64Out -Destination $stagedCpArm64
            }

            if ($Sign) {
                if ($buildControlPanel) {
                    Write-Step 'Signing WinUI 3 Control Panel executables'
                    if ($buildX64) {
                        Invoke-SignFile -SignToolPath $resolvedSignTool -Thumbprint $resolvedCpThumbprint -TimestampServer $TimestampUrl -FilePath $stagedCpAmd64
                    }
                    if ($buildArm64) {
                        Invoke-SignFile -SignToolPath $resolvedSignTool -Thumbprint $resolvedCpThumbprint -TimestampServer $TimestampUrl -FilePath $stagedCpArm64
                    }
                }

                if ($buildDrivers) {
                    Write-Step 'Signing driver binaries'
                    if ($buildX64) {
                        Invoke-SignFile -SignToolPath $resolvedSignTool -Thumbprint $resolvedDriverThumbprint -TimestampServer $TimestampUrl -FilePath $stagedAmd64Dll
                        Invoke-SignFile -SignToolPath $resolvedSignTool -Thumbprint $resolvedDriverThumbprint -TimestampServer $TimestampUrl -FilePath $stagedAmd64Sys
                    }
                    if ($buildArm64) {
                        Invoke-SignFile -SignToolPath $resolvedSignTool -Thumbprint $resolvedDriverThumbprint -TimestampServer $TimestampUrl -FilePath $stagedArm64Dll
                        Invoke-SignFile -SignToolPath $resolvedSignTool -Thumbprint $resolvedDriverThumbprint -TimestampServer $TimestampUrl -FilePath $stagedArm64Sys
                    }

                    Write-Step 'Generating driver catalogs'
                    $amd64CatPath = Join-Path $outAmd64Dir 'AmtPtpDevice.cat'
                    $arm64CatPath = Join-Path $outArm64Dir 'AmtPtpDevice.cat'
                    if ($buildX64) {
                        Invoke-NativeTool -FilePath $resolvedInf2Cat -Arguments @("/driver:$outAmd64Dir", '/os:10_X64') -Description 'inf2cat AMD64'
                        if (-not (Test-Path -LiteralPath $amd64CatPath -PathType Leaf)) {
                            throw "Expected catalog file was not created by inf2cat: $amd64CatPath"
                        }
                    }
                    if ($buildArm64) {
                        Invoke-NativeTool -FilePath $resolvedInf2Cat -Arguments @("/driver:$outArm64Dir", '/os:10_RS3_ARM64') -Description 'inf2cat ARM64'
                        if (-not (Test-Path -LiteralPath $arm64CatPath -PathType Leaf)) {
                            throw "Expected catalog file was not created by inf2cat: $arm64CatPath"
                        }
                    }

                    Write-Step 'Signing driver catalogs'
                    if ($buildX64) {
                        Invoke-SignFile -SignToolPath $resolvedSignTool -Thumbprint $resolvedDriverThumbprint -TimestampServer $TimestampUrl -FilePath $amd64CatPath
                    }
                    if ($buildArm64) {
                        Invoke-SignFile -SignToolPath $resolvedSignTool -Thumbprint $resolvedDriverThumbprint -TimestampServer $TimestampUrl -FilePath $arm64CatPath
                    }
                }
            }

            if ($CreateCabs) {
                Write-Step 'Creating driver CAB archives'
                $makeCabPath = Resolve-ToolPath -ToolName 'makecab.exe'

                if ($buildX64) {
                    Invoke-CreateDriverCab `
                        -MakeCabPath $makeCabPath `
                        -CabFileName 'drivers_x64.cab' `
                        -DestinationSubDir 'AMD64' `
                        -InfPath $stagedAmd64Inf `
                        -DllPath $stagedAmd64Dll `
                        -SysPath $stagedAmd64Sys `
                        -DllPdbPath $stagedAmd64DllPdb `
                        -SysPdbPath $stagedAmd64SysPdb `
                        -OutputDirectory $stagingDir
                }

                if ($buildArm64) {
                    Invoke-CreateDriverCab `
                        -MakeCabPath $makeCabPath `
                        -CabFileName 'drivers_arm64.cab' `
                        -DestinationSubDir 'ARM64' `
                        -InfPath $stagedArm64Inf `
                        -DllPath $stagedArm64Dll `
                        -SysPath $stagedArm64Sys `
                        -DllPdbPath $stagedArm64DllPdb `
                        -SysPdbPath $stagedArm64SysPdb `
                        -OutputDirectory $stagingDir
                }
            }

            Write-Step "Publishing build outputs to $resolvedOutputDir"
            Publish-StagedDirectory -StagingDir $stagingDir -DestinationDir $resolvedOutputDir
        } finally {
            if (Test-Path -LiteralPath $stagingDir) {
                Remove-Item -LiteralPath $stagingDir -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    } finally {
        if (-not [string]::IsNullOrWhiteSpace($generatedInfDir) -and (Test-Path -LiteralPath $generatedInfDir)) {
            Remove-Item -LiteralPath $generatedInfDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    Write-Step "Build succeeded: $resolvedOutputDir"
    exit 0
} catch {
    Write-Error $_.Exception.Message
    $exitCode = if ($script:LastNativeExitCode -ne 0) { $script:LastNativeExitCode } else { 1 }
    exit $exitCode
}
