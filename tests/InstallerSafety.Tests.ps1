BeforeAll {
    $script:installer = Join-Path $PSScriptRoot '..' 'install.ps1'
    $script:installerAst = [System.Management.Automation.Language.Parser]::ParseFile(
        $script:installer, [ref]$null, [ref]$null)
    $script:pathsAst = [System.Management.Automation.Language.Parser]::ParseFile(
        (Join-Path $PSScriptRoot '..' 'scripts' 'paths.ps1'), [ref]$null, [ref]$null)
    function Get-FunctionText($Ast, $Name) {
        $Ast.Find({ param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $Name
        }, $true).Extent.Text
    }
    # Load the production functions without downloading or installing anything.
    foreach ($name in 'Install-PsBashWindowsPackage', 'Get-TempFolder', 'Get-FullFolder', 'Add-PathEntry', 'New-AdministratorsFolder') {
        . ([scriptblock]::Create((Get-FunctionText $script:installerAst $name)))
    }
}

Describe 'Installer safety' {
    It 'resolves Windows paths without HOME or INSTALL_ROOT' -Skip:(-not $IsWindows) {
        $savedHome = $env:HOME
        $savedRoot = $env:INSTALL_ROOT
        try {
            $env:HOME = $null
            $env:INSTALL_ROOT = $null
            $text = [IO.File]::ReadAllText($script:installer)
            $prefix = $text.Substring(0, $text.IndexOf('# --- Resolve version ---'))
            { & ([scriptblock]::Create($prefix)) -InstallDir (Join-Path $TestDrive 'package') } | Should -Not -Throw
        } finally {
            $env:HOME = $savedHome
            $env:INSTALL_ROOT = $savedRoot
        }
    }

    # Runs install.ps1 up to the download: nothing is fetched or written.
    It 'installs for all users into Program Files, and only as administrator' -Skip:(-not $IsWindows) {
        $text = [IO.File]::ReadAllText($script:installer)
        $prefix = [scriptblock]::Create($text.Substring(0, $text.IndexOf('# --- Resolve version ---')) + "`n`$InstallDir")
        { & $prefix -AllUsers -InstallDir (Join-Path $TestDrive 'package') } | Should -Throw '*leave out -InstallDir*'
        $me = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
        if ($me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            & $prefix -AllUsers | Should -Be (Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'ps-bash')
        } else {
            { & $prefix -AllUsers } | Should -Throw '*runs as administrator*'
        }
    }

    It 'refuses -AllUsers outside Windows' -Skip:$IsWindows {
        $text = [IO.File]::ReadAllText($script:installer)
        $prefix = [scriptblock]::Create($text.Substring(0, $text.IndexOf('# --- Resolve version ---')))
        { & $prefix -AllUsers } | Should -Throw '-AllUsers is for Windows.'
    }

    It 'keeps the rights of the administrators folder after the move' -Skip:(-not $IsWindows) {
        $me = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
        if (-not $me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            Set-ItResult -Skipped -Because 'only an administrator can give a folder to the administrators'
            return
        }
        $work = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
        $package = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
        New-AdministratorsFolder $work
        $stage = Join-Path $work 'stage'
        New-Item -ItemType Directory -Path $stage | Out-Null
        Set-Content -LiteralPath (Join-Path $stage 'ps-bash.exe') -Value 'new'
        Install-PsBashWindowsPackage -Stage $stage -InstallDir $package
        foreach ($item in $package, (Join-Path $package 'ps-bash.exe')) {
            $rules = (Get-Acl -LiteralPath $item).GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])
            $full = @($rules | Where-Object { $_.FileSystemRights -band [Security.AccessControl.FileSystemRights]::WriteData })
            ($full.IdentityReference.Value | Sort-Object -Unique) -join ' ' | Should -Be 'S-1-5-18 S-1-5-32-544'
        }
    }

    It 'adds a folder to a Path value once and keeps its variables' -Skip:(-not $IsWindows) {
        $name = 'Software\ps-bash-test-' + [guid]::NewGuid().ToString('N')
        $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($name)
        try {
            $key.SetValue('Path', '%SystemRoot%\system32;C:\a;', [Microsoft.Win32.RegistryValueKind]::ExpandString)
            Add-PathEntry $key 'C:\b c' | Should -BeTrue
            Add-PathEntry $key 'C:\b c' | Should -BeFalse
            $key.GetValue('Path', '', 'DoNotExpandEnvironmentNames') | Should -BeExactly '%SystemRoot%\system32;C:\a;C:\b c'
            $key.GetValueKind('Path') | Should -Be 'ExpandString'
        } finally {
            $key.Dispose()
            [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKey($name)
        }
    }

    BeforeEach {
        $stage = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
        $target = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $stage | Out-Null
        Set-Content -LiteralPath (Join-Path $stage 'ps-bash.exe') -Value 'new'
    }

    It 'refuses a shared directory and preserves its existing backup' {
        New-Item -ItemType Directory -Path $target, "$target.previous" | Out-Null
        Set-Content -LiteralPath (Join-Path $target 'other-tool.exe') -Value 'valuable tool'
        Set-Content -LiteralPath (Join-Path "$target.previous" 'backup.txt') -Value 'valuable backup'

        { Install-PsBashWindowsPackage -Stage $stage -InstallDir $target } | Should -Throw '*unowned directory*'

        Get-Content -LiteralPath (Join-Path $target 'other-tool.exe') | Should -Be 'valuable tool'
        Get-Content -LiteralPath (Join-Path "$target.previous" 'backup.txt') | Should -Be 'valuable backup'
        Test-Path -LiteralPath $stage | Should -BeTrue
    }

    It 'installs fresh packages and retains the original on upgrade' {
        Install-PsBashWindowsPackage -Stage $stage -InstallDir ($target + [IO.Path]::DirectorySeparatorChar)
        [IO.File]::ReadAllText((Join-Path $target '.ps-bash-package')) | Should -Be 'ps-bash'
        New-Item -ItemType Directory -Path $stage | Out-Null
        Set-Content -LiteralPath (Join-Path $stage 'ps-bash.exe') -Value 'upgraded'

        Install-PsBashWindowsPackage -Stage $stage -InstallDir $target

        Get-Content -LiteralPath (Join-Path $target 'ps-bash.exe') | Should -Be 'upgraded'
        $backups = @(Get-ChildItem -Directory -LiteralPath $TestDrive | Where-Object Name -Like "$([IO.Path]::GetFileName($target)).previous-*")
        $backups.Count | Should -Be 1
        Get-Content -LiteralPath (Join-Path $backups[0].FullName 'ps-bash.exe') | Should -Be 'new'
    }

    It 'restores the original package when promotion fails' {
        New-Item -ItemType Directory -Path $target | Out-Null
        [IO.File]::WriteAllText((Join-Path $target '.ps-bash-package'), 'ps-bash')
        Set-Content -LiteralPath (Join-Path $target 'ps-bash.exe') -Value 'original'
        # Pester 6 throws for a filtered mock with no default: pass other moves (the backup) through.
        Mock Move-Item { [IO.Directory]::Move($LiteralPath, $Destination) }
        Mock Move-Item { throw 'promotion failed' } -ParameterFilter { $LiteralPath -eq $stage }

        { Install-PsBashWindowsPackage -Stage $stage -InstallDir $target } | Should -Throw '*promotion failed*'

        Get-Content -LiteralPath (Join-Path $target 'ps-bash.exe') | Should -Be 'original'
    }
}

# Only the functions that pick a folder run here, never a script that writes to one or deletes it.
Describe 'Script folders' {
    BeforeEach {
        $saved = @{}
        foreach ($name in 'TEMP', 'TMP', 'TMPDIR', 'PSBASH_TEST_FOLDER') { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
        $good = [IO.Path]::TrimEndingDirectorySeparator((Get-Item -LiteralPath $TestDrive).FullName)
    }

    AfterEach {
        foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    }

    It 'install.ps1 and scripts/paths.ps1 hold the same <_>' -ForEach 'Get-TempFolder', 'Get-FullFolder' {
        (Get-FunctionText $installerAst $_) | Should -BeExactly (Get-FunctionText $pathsAst $_)
    }

    It 'takes TEMP before TMP' -Skip:(-not $IsWindows) {
        $env:TEMP = "$good\"
        $env:TMP = [IO.Path]::GetPathRoot($good)
        Get-TempFolder | Should -Be $good
    }

    It 'stops when TEMP and TMP are <_>' -Skip:(-not $IsWindows) -ForEach 'missing', 'C:\', 'C:\Windows\..', 'C:', 'temp', '\temp', 'C:\no such folder here' {
        $env:TEMP = $env:TMP = if ($_ -eq 'missing') { $null } else { $_ }
        { Get-TempFolder } | Should -Throw 'No folder for temporary files*'
    }

    It 'uses /tmp for a TMPDIR that is <_>' -Skip:$IsWindows -ForEach 'missing', '/', '/usr/..', 'temp', '/no such folder here' {
        $env:TMPDIR = if ($_ -eq 'missing') { $null } else { $_ }
        Get-TempFolder | Should -Be '/tmp'
    }

    It 'uses a full TMPDIR' -Skip:$IsWindows {
        $env:TMPDIR = "$good/"
        Get-TempFolder | Should -Be $good
    }

    It 'names the variable that holds no full path (<_>)' -ForEach 'missing', 'folder', './folder' {
        $env:PSBASH_TEST_FOLDER = if ($_ -eq 'missing') { $null } else { $_ }
        { Get-FullFolder PSBASH_TEST_FOLDER } | Should -Throw 'PSBASH_TEST_FOLDER must be set to a full path*'
    }

    It 'install.sh: HOME=<HomeDir> INSTALL_DIR=<Dir> gives <Expected>' -Skip:$IsWindows -ForEach @(
        @{ HomeDir = '/home/u'; Dir = '';         Expected = '/home/u/.local/bin'; Status = 0 }
        @{ HomeDir = '/home/u'; Dir = '/opt/bin'; Expected = '/opt/bin'; Status = 0 }
        @{ HomeDir = '';        Dir = '';         Expected = 'HOME is not set: set it, or set INSTALL_DIR to a full path.'; Status = 1 }
        @{ HomeDir = '';        Dir = '/opt/bin'; Expected = '/opt/bin'; Status = 0 }
        @{ HomeDir = 'u';       Dir = '';         Expected = "INSTALL_DIR must be a full path; it is 'u/.local/bin'."; Status = 1 }
        @{ HomeDir = '/home/u'; Dir = 'bin';      Expected = "INSTALL_DIR must be a full path; it is 'bin'."; Status = 1 }
    ) {
        $text = [IO.File]::ReadAllText((Join-Path $PSScriptRoot '..' 'install.sh'))
        $function = [regex]::Match($text, '(?ms)^install_folder\(\) \{$.*?^\}$').Value
        $function | Should -Not -BeNullOrEmpty
        # Assigned the way install.sh does it: a refusal must end the script there.
        $script = "set -euo pipefail`n$function`nHOME=`$1`nfolder=`$(install_folder INSTALL_DIR `"`$2`" .local/bin)`necho `"`$folder`""
        $output = & bash --noprofile --norc -c $script install.sh $HomeDir $Dir 2>&1
        $LASTEXITCODE | Should -Be $Status
        "$output".TrimEnd() | Should -BeExactly $Expected # PowerShell 7.7 keeps the line end of a stderr line
    }
}
