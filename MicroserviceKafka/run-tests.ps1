# Runs all test projects inside a Linux container against the docker-compose SQL Server.
# Smart App Control blocks locally built DLLs on Windows, so "dotnet test" on the host fails
# with "An Application Control policy has blocked this file".
#   .\run-tests.ps1
Set-Location $PSScriptRoot

docker compose up -d --wait sqlserver
if ($LASTEXITCODE -ne 0) { Write-Error "SQL Server container did not start."; exit $LASTEXITCODE }

docker compose --profile test run --rm --build tests
exit $LASTEXITCODE
