# Remakes the showcase video of the README, docs/tour.mp4 and docs/tour.gif: makes up two months of usage,
# films the app on it (off screen, beside the one that is running) and cuts the film. Needs uv (https://docs.astral.sh/uv).
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$demo, $film = "$root\artifacts\demo", "$root\artifacts\tour"

uv run "$PSScriptRoot\demo-data.py" $demo
if ($LASTEXITCODE -ne 0) { throw 'demo-data.py failed' }

$before = $env:AVACODESTATS_DATA
try {
    $env:AVACODESTATS_DATA = $demo
    dotnet run --project "$root\src\AvaCodeStats" -c Release -- --tour $film
    if ($LASTEXITCODE -ne 0) { throw "Filming failed; see $demo\errors.log" }
}
finally { $env:AVACODESTATS_DATA = $before }

uv run "$PSScriptRoot\make-video.py" $film
if ($LASTEXITCODE -ne 0) { throw 'make-video.py failed' }
