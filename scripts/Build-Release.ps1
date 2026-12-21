[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$configuredVersion = ([xml](Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
if (!$Version) { $Version = $configuredVersion }
if ($Version -ne $configuredVersion) { throw "The tag version $Version must match Directory.Build.props ($configuredVersion)." }

function Invoke-Dotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed with exit code $LASTEXITCODE." }
}

Push-Location $root
try {
    $stage = (New-Item -ItemType Directory -Path (Join-Path $root ('artifacts/staging/' + [guid]::NewGuid())) -Force).FullName
    $app = Join-Path $stage 'app'
    $packed = Join-Path $stage 'packages'
    $release = Join-Path $root "artifacts/releases/$Version"
    $project = 'src/BmhTrakt/BmhTrakt.csproj'
    $cli = 'src/BmhTrakt.Cli/BmhTrakt.Cli.csproj'
    $tests = 'tests/BmhTrakt.Tests/BmhTrakt.Tests.csproj'

    Invoke-Dotnet tool restore --configfile NuGet.Config
    Invoke-Dotnet restore $tests --locked-mode --configfile NuGet.Config
    Invoke-Dotnet run --project $tests -c Release --no-restore
    $publicBuild = @('-p:ContinuousIntegrationBuild=true', '-p:DebugSymbols=false', '-p:DebugType=None', '-p:CopyOutputSymbolsToPublishDirectory=false')
    Invoke-Dotnet build $project -c Release -r win-x64 --no-restore '-t:Rebuild' @publicBuild
    Invoke-Dotnet publish $project -c Release -r win-x64 --self-contained false --no-build -o $app @publicBuild
    $agent = Join-Path $app 'agent'
    Invoke-Dotnet publish $cli -c Release -r win-x64 --self-contained false --no-restore '-p:PublishSingleFile=true' -o $agent @publicBuild
    $agentExe = Join-Path $agent 'bmhtrakt-cli.exe'
    if ((& $agentExe --version) -ne $Version -or $LASTEXITCODE -ne 0) { throw 'Unexpected CLI version.' }
    if (@(Get-ChildItem -LiteralPath $agent -File).Count -ne 1) { throw 'The agent must be a single executable.' }
    $assemblyBytes = [IO.File]::ReadAllBytes((Join-Path $app 'BmhTrakt.dll'))
    foreach ($encoding in @([Text.Encoding]::ASCII, [Text.Encoding]::Unicode)) {
        $assemblyText = $encoding.GetString($assemblyBytes)
        foreach ($localPath in @($root, [Environment]::GetFolderPath('UserProfile'))) {
            if ($assemblyText.IndexOf($localPath, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
                throw 'The application assembly contains a local build path.'
            }
        }
    }
    if (Get-ChildItem -Path $app -Recurse -File -Filter '*.pdb') { throw 'Debug symbols found in the publish directory.' }
    Invoke-Dotnet vpk pack --packId BmhTrakt.Desktop --packTitle BmhTrakt --packAuthors 'BmhTrakt contributors' `
        --packVersion $Version --packDir $app --mainExe BmhTrakt.exe --icon src/BmhTrakt/Sync.ico `
        --runtime win-x64 --channel win --framework 'net8-x64-desktop' --shortcuts StartMenuRoot --noPortable --delta None --outputDir $packed

    $names = @('BmhTrakt.Desktop-win-Setup.exe', "BmhTrakt.Desktop-$Version-full.nupkg", 'releases.win.json')
    foreach ($name in $names) {
        if (!(Test-Path -LiteralPath (Join-Path $packed $name) -PathType Leaf)) { throw "Missing release asset $name" }
    }
    $feed = Get-Content -Raw -LiteralPath (Join-Path $packed 'releases.win.json') | ConvertFrom-Json
    $asset = @($feed.Assets | Where-Object { $_.Type -eq 'Full' -and $_.Version -eq $Version })
    if ($asset.Count -ne 1 -or $asset[0].FileName -ne $names[1] -or
        $asset[0].SHA256 -ne (Get-FileHash -LiteralPath (Join-Path $packed $names[1])).Hash) {
        throw 'The release feed does not match the packaged application.'
    }
    New-Item -ItemType Directory -Force -Path $release | Out-Null
    $checksums = foreach ($name in $names) {
        $file = Join-Path $release $name
        Copy-Item -LiteralPath (Join-Path $packed $name) -Destination $file -Force
        (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' + $name
    }
    [IO.File]::WriteAllLines((Join-Path $release 'SHA256SUMS.txt'), [string[]]$checksums)
    Write-Host "Release assets: $release"
}
finally { Pop-Location }
