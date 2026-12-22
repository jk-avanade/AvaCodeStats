# Remakes what the README shows: docs/screenshots, docs/tour.mp4 and docs/tour.gif. It makes up two months of usage, takes the
# pictures and films the app on that (off screen, beside the one that is running), and cuts the film.
# Needs uv (https://docs.astral.sh/uv).
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$demo, $film = "$root\artifacts\demo", "$root\artifacts\tour"

uv run "$PSScriptRoot\demo-data.py" $demo
if ($LASTEXITCODE -ne 0) { throw 'demo-data.py failed' }

$before = $env:AVACODESTATS_DATA
try {
    $env:AVACODESTATS_DATA = $demo
    foreach ($job in ('--screenshots', "$root\docs\screenshots"), ('--tour', $film)) {
        dotnet run --project "$root\src\AvaCodeStats" -c Release -- @job
        if ($LASTEXITCODE -ne 0) { throw "$($job[0]) failed; see $demo\errors.log" }
    }
}
finally { $env:AVACODESTATS_DATA = $before }

uv run "$PSScriptRoot\make-video.py" $film
if ($LASTEXITCODE -ne 0) { throw 'make-video.py failed' }
