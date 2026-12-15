# Tests, then publishes both apps as single self-contained exes into .\dist.
#   .\build.ps1            # test + publish
#   .\build.ps1 -SkipTests # publish only
param([switch]$SkipTests)

$ErrorActionPreference = "Stop"
$projectRoot = [System.IO.Path]::GetFullPath($PSScriptRoot)
$outputDirectory = Join-Path $projectRoot "dist"
$stagingRoot = Join-Path $projectRoot "obj\publish"

# Both folders are deleted and recreated below, so make sure they are where we expect.
if ([System.IO.Path]::GetFullPath($outputDirectory) -ne (Join-Path $projectRoot "dist")) {
  throw "안전하지 않은 출력 경로: $outputDirectory"
}
if ([System.IO.Path]::GetFullPath($stagingRoot) -ne (Join-Path $projectRoot "obj\publish")) {
  throw "안전하지 않은 임시 출력 경로: $stagingRoot"
}

$apps = @(
  @{ Name = "StreamingChatRanker"; Project = "src\StreamingChatRanker\StreamingChatRanker.csproj" },
  @{ Name = "ChatBossBattle"; Project = "src\ChatBossBattle\ChatBossBattle.csproj" }
)
$tests = @(
  "tests\StreamingChatRanker.SelfTest\StreamingChatRanker.SelfTest.csproj",
  "tests\ChatBossBattle.SelfTest\ChatBossBattle.SelfTest.csproj"
)

if (-not $SkipTests) {
  foreach ($test in $tests) {
    dotnet run --project (Join-Path $projectRoot $test) --configuration Release
    if ($LASTEXITCODE -ne 0) {
      throw "자체 테스트 실패: $test"
    }
  }
}

if (Test-Path -LiteralPath $stagingRoot) {
  Remove-Item -LiteralPath $stagingRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null

foreach ($app in $apps) {
  $staging = Join-Path $stagingRoot $app.Name
  dotnet publish (Join-Path $projectRoot $app.Project) `
    --configuration Release `
    --runtime win-x64 `
    --self-contained true `
    --output $staging `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false
  if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish 실패: $($app.Name) (ExitCode: $LASTEXITCODE)"
  }

  $executable = Join-Path $outputDirectory "$($app.Name).exe"
  Copy-Item -LiteralPath (Join-Path $staging "$($app.Name).exe") -Destination $executable -Force

  # Start the published exe once with sample data in a throwaway folder: it draws every screen,
  # saves them as images and exits. A broken screen fails here instead of on a streamer's PC.
  $smoke = Join-Path $stagingRoot "smoke-$($app.Name)"
  $process = Start-Process -FilePath $executable -PassThru -ArgumentList @(
    "--data-dir", "`"$smoke\data`"", "--screenshot", "`"$smoke\screens`"", "--port", "27891")
  if (-not $process.WaitForExit(60000)) {
    $process.Kill()
    throw "화면 점검 시간 초과: $($app.Name)"
  }
  if ($process.ExitCode -ne 0 -or -not (Get-ChildItem -Path "$smoke\screens" -Filter *.png -ErrorAction SilentlyContinue)) {
    throw "화면 점검 실패: $($app.Name) (ExitCode: $($process.ExitCode))"
  }

  Write-Host "완료: $executable"
}
