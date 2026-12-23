# Folders the repository's scripts write to and delete from. Dot-source this file. install.ps1 is run on its own, without
# the repository, so it carries a copy of both functions; tests/InstallerSafety.Tests.ps1 fails when they differ.

function Get-TempFolder {
    # The folder for temporary files, or an error. Never the root of a drive and never a folder relative to the current one:
    # [IO.Path]::GetTempPath() gives the Windows folder, or no path at all, when the variables are missing or empty.
    $names = if ($IsWindows) { @($env:TEMP, $env:TMP) } else { @($env:TMPDIR, '/tmp') }
    foreach ($name in $names) {
        if (-not $name -or -not [IO.Path]::IsPathFullyQualified($name)) { continue }
        $folder = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($name))
        if ($folder -ne [IO.Path]::GetPathRoot($folder) -and [IO.Directory]::Exists($folder)) { return $folder }
    }
    throw 'No folder for temporary files: set TEMP (TMPDIR on Linux and macOS) to the full path of an existing folder.'
}

function Get-FullFolder {
    # The value of a variable that names a folder, or an error when it is no full path.
    param([string]$Name)
    $value = [Environment]::GetEnvironmentVariable($Name)
    if (-not $value -or -not [IO.Path]::IsPathFullyQualified($value)) { throw "$Name must be set to a full path; it is '$value'." }
    $value
}
