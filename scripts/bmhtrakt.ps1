$cli = Join-Path $env:LOCALAPPDATA 'BmhTrakt\Agent\bmhtrakt-cli.exe'
if (!(Test-Path -LiteralPath $cli -PathType Leaf)) {
    Write-Error 'Install and start BmhTrakt 1.4.0 or later to set up the CLI.'
    exit 1
}
& $cli @args
exit $LASTEXITCODE
