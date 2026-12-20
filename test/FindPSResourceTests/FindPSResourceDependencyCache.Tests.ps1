# Copyright (c) Microsoft Corporation.
# Licensed under the MIT License.

$modPath = "$psscriptroot/../PSGetTestUtils.psm1"
Import-Module $modPath -Force -Verbose

Describe 'Test Find-PSResource with the PowerShell Gallery dependency cache' -tags 'CI' {

    BeforeAll {
        $PSGalleryName = Get-PSGalleryName
        Get-NewPSResourceRepositoryFile

        # Fixture: a LocalDependencyCache database trimmed to Az.Compute 11.12.0, Az.Accounts 5.5.5 (its dependency),
        # PowerShellGet 2.2.6 (latest stable, not latest including prerelease), and PackageManagement 1.4.8.1 (its dependency).
        $fixturePath = Join-Path $PSScriptRoot '..' 'testFiles' 'DependencyCache' 'psgallery-cache.sqlite'
        $module = Get-Module Microsoft.PowerShell.PSResourceGet
        if (-not $module) {
            $module = Import-Module Microsoft.PowerShell.PSResourceGet -PassThru
        }
        $modulePath = $module.Path

        function New-TestCacheDirectory {
            param([switch] $Corrupt, [switch] $Empty, [datetime] $CheckedUtc = [datetime]::UtcNow, [Nullable[datetime]] $AttemptUtc)

            $directory = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
            $null = New-Item -ItemType Directory -Path $directory
            if ($Empty) {
                return $directory
            }

            $databasePath = Join-Path $directory 'psgallery-cache-fixture.sqlite'
            if ($Corrupt) {
                Set-Content -Path $databasePath -Value 'not a SQLite database'
            }
            else {
                Copy-Item -Path $fixturePath -Destination $databasePath
            }

            # A fresh state file makes PSResourceGet use the local database without checking the published manifest.
            $state = @{ version = 'fixture'; checkedUtc = $CheckedUtc.ToString('o') }
            if ($AttemptUtc) {
                $state.attemptUtc = ([datetime] $AttemptUtc).ToString('o')
            }
            $state | ConvertTo-Json | Set-Content -Path (Join-Path $directory 'state.json')

            $directory
        }

        # The cache is per process, so each scenario runs in a new PowerShell process.
        function Invoke-FindWithCache {
            param(
                [string] $Command,
                [string] $CacheDirectory,
                [switch] $Disabled
            )

            $enabled = if ($Disabled) { '' } else { '1' }
            $script = @"
`$env:PSRESOURCEGET_DEPENDENCY_CACHE_PATH = '$CacheDirectory'
`$env:PSRESOURCEGET_DEPENDENCY_CACHE_URL = 'https://localhost:1/psgallery-cache.manifest.json'
`$env:PSRESOURCEGET_DEPENDENCY_CACHE = '$enabled'
Import-Module '$modulePath' -Force
`$DebugPreference = 'Continue'
`$output = & { $Command } 5>&1
[pscustomobject]@{
    Results = @(`$output | Where-Object { `$_ -is [Microsoft.PowerShell.PSResourceGet.UtilClasses.PSResourceInfo] } |
        ForEach-Object { [pscustomobject]@{ Name = `$_.Name; Version = `$_.Version.ToString(); Prerelease = `$_.Prerelease; Description = `$_.Description; Repository = `$_.Repository } })
    CacheHits = @(`$output | Where-Object { `$_ -is [System.Management.Automation.DebugRecord] -and `$_.Message -like 'Found * in the PowerShell Gallery dependency cache.' } |
        ForEach-Object { `$_.Message })
    CacheMessages = @(`$output | Where-Object { `$_ -is [System.Management.Automation.DebugRecord] -and `$_.Message -like '*PowerShell Gallery dependency cache*' } |
        ForEach-Object { `$_.Message })
} | ConvertTo-Json -Depth 4
"@
            pwsh -NoProfile -NonInteractive -Command $script | ConvertFrom-Json
        }
    }

    AfterAll {
        Get-RevertPSResourceRepositoryFile
    }

    It "finds the latest version of a cached package from the cache" {
        $res = Invoke-FindWithCache -CacheDirectory (New-TestCacheDirectory) -Command "Find-PSResource -Name Az.Accounts -Repository $PSGalleryName"
        $res.Results.Count | Should -Be 1
        $res.Results[0].Name | Should -Be 'Az.Accounts'
        $res.Results[0].Version | Should -Be '5.5.5'
        $res.Results[0].Repository | Should -Be $PSGalleryName
        $res.Results[0].Description | Should -Not -BeNullOrEmpty
        $res.CacheHits | Should -Contain "Found 'Az.Accounts' version '5.5.5' in the PowerShell Gallery dependency cache."
    }

    It "finds a specific cached version from the cache" {
        $res = Invoke-FindWithCache -CacheDirectory (New-TestCacheDirectory) -Command "Find-PSResource -Name PowerShellGet -Version 2.2.6 -Repository $PSGalleryName"
        $res.Results[0].Version | Should -Be '2.2.6'
        $res.CacheHits | Should -Contain "Found 'PowerShellGet' version '2.2.6' in the PowerShell Gallery dependency cache."
    }

    It "resolves dependencies from the cache" {
        $res = Invoke-FindWithCache -CacheDirectory (New-TestCacheDirectory) -Command "Find-PSResource -Name Az.Compute -Repository $PSGalleryName -IncludeDependencies"
        ($res.Results | ForEach-Object { "$($_.Name) $($_.Version)" }) | Should -Be @('Az.Compute 11.12.0', 'Az.Accounts 5.5.5')
        $res.CacheHits.Count | Should -Be 2
    }

    It "uses the Gallery for a version that is not cached" {
        $res = Invoke-FindWithCache -CacheDirectory (New-TestCacheDirectory) -Command "Find-PSResource -Name PowerShellGet -Version 2.2.5 -Repository $PSGalleryName"
        $res.Results[0].Version | Should -Be '2.2.5'
        $res.CacheHits | Should -BeNullOrEmpty
    }

    It "uses the Gallery for the latest prerelease when the cached version is not the latest including prerelease" {
        $res = Invoke-FindWithCache -CacheDirectory (New-TestCacheDirectory) -Command "Find-PSResource -Name PowerShellGet -Prerelease -Repository $PSGalleryName"
        $res.Results[0].Name | Should -Be 'PowerShellGet'
        $res.CacheHits | Should -BeNullOrEmpty
    }

    It "uses the Gallery for a package that is not cached" {
        $res = Invoke-FindWithCache -CacheDirectory (New-TestCacheDirectory) -Command "Find-PSResource -Name test_module -Repository $PSGalleryName"
        $res.Results[0].Name | Should -Be 'test_module'
        $res.Results[0].Version | Should -Be '5.0.0.0'
        $res.CacheHits | Should -BeNullOrEmpty
    }

    It "never uses the cache for wildcard searches" {
        $res = Invoke-FindWithCache -CacheDirectory (New-TestCacheDirectory) -Command "Find-PSResource -Name 'Az.Account*' -Repository $PSGalleryName"
        $res.Results.Name | Should -Contain 'Az.Accounts'
        $res.CacheHits | Should -BeNullOrEmpty
    }

    It "does not use the cache unless it is enabled" {
        $res = Invoke-FindWithCache -CacheDirectory (New-TestCacheDirectory) -Disabled -Command "Find-PSResource -Name Az.Accounts -Repository $PSGalleryName"
        $res.Results[0].Name | Should -Be 'Az.Accounts'
        $res.CacheHits | Should -BeNullOrEmpty
    }

    It "ignores a cache that is not a valid database" {
        $res = Invoke-FindWithCache -CacheDirectory (New-TestCacheDirectory -Corrupt) -Command "Find-PSResource -Name PowerShellGet -Version 2.2.6 -Repository $PSGalleryName"
        $res.Results[0].Version | Should -Be '2.2.6'
        $res.CacheHits | Should -BeNullOrEmpty
    }

    It "does not check an unreachable manifest again in the next process" {
        $directory = New-TestCacheDirectory -Empty
        $first = Invoke-FindWithCache -CacheDirectory $directory -Command "Find-PSResource -Name Az.Accounts -Repository $PSGalleryName"
        $first.Results[0].Name | Should -Be 'Az.Accounts'
        $first.CacheMessages -join "`n" | Should -Match 'is unavailable'

        $second = Invoke-FindWithCache -CacheDirectory $directory -Command "Find-PSResource -Name Az.Accounts -Repository $PSGalleryName"
        $second.Results[0].Name | Should -Be 'Az.Accounts'
        $second.CacheMessages -join "`n" | Should -Match 'recent check .* did not complete; not checking again'
        $second.CacheMessages -join "`n" | Should -Not -Match 'is unavailable'
    }

    It "uses the existing cache without checking when a recent check did not complete" {
        $directory = New-TestCacheDirectory -CheckedUtc ([datetime]::UtcNow.AddHours(-2)) -AttemptUtc ([datetime]::UtcNow.AddMinutes(-5))
        $res = Invoke-FindWithCache -CacheDirectory $directory -Command "Find-PSResource -Name Az.Accounts -Repository $PSGalleryName"
        $res.CacheHits | Should -Contain "Found 'Az.Accounts' version '5.5.5' in the PowerShell Gallery dependency cache."
        $res.CacheMessages -join "`n" | Should -Match "did not complete; using version 'fixture'"
    }

    It "checks the manifest again once the last check is older than an hour" {
        $directory = New-TestCacheDirectory -CheckedUtc ([datetime]::UtcNow.AddHours(-2)) -AttemptUtc ([datetime]::UtcNow.AddHours(-2))
        $res = Invoke-FindWithCache -CacheDirectory $directory -Command "Find-PSResource -Name Az.Accounts -Repository $PSGalleryName"
        $res.CacheMessages -join "`n" | Should -Match 'Could not check for a newer PowerShell Gallery dependency cache'
        $res.CacheHits | Should -Contain "Found 'Az.Accounts' version '5.5.5' in the PowerShell Gallery dependency cache."
    }
}
