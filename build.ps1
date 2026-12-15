$ErrorActionPreference = "Stop"
$projectRoot = [System.IO.Path]::GetFullPath($PSScriptRoot)
$appProject = Join-Path $projectRoot "src\ChzzkChatRanker\ChzzkChatRanker.csproj"
$outputDirectory = Join-Path $projectRoot "dist"
$stagingDirectory = Join-Path $projectRoot "obj\publish-ranker"

$resolvedOutputDirectory = [System.IO.Path]::GetFullPath($outputDirectory)
if ((Split-Path -Parent $resolvedOutputDirectory) -ne $projectRoot -or
    (Split-Path -Leaf $resolvedOutputDirectory) -ne "dist") {
  throw "안전하지 않은 출력 경로: $resolvedOutputDirectory"
}

$resolvedStagingDirectory = [System.IO.Path]::GetFullPath($stagingDirectory)
$expectedStagingParent = [System.IO.Path]::GetFullPath((Join-Path $projectRoot "obj"))
if ((Split-Path -Parent $resolvedStagingDirectory) -ne $expectedStagingParent -or
    (Split-Path -Leaf $resolvedStagingDirectory) -ne "publish-ranker") {
  throw "안전하지 않은 임시 출력 경로: $resolvedStagingDirectory"
}

if (Test-Path -LiteralPath $resolvedStagingDirectory) {
  Remove-Item -LiteralPath $resolvedStagingDirectory -Recurse -Force
}

dotnet publish $appProject `
  --configuration Release `
  --runtime win-x64 `
  --self-contained true `
  --output $stagingDirectory `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:DebugType=None `
  -p:DebugSymbols=false

if ($LASTEXITCODE -ne 0) {
  throw "dotnet publish 실패 (ExitCode: $LASTEXITCODE)"
}

New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
$appExecutable = Join-Path $outputDirectory "ChzzkChatRanker.exe"
$stagedExecutable = Join-Path $stagingDirectory "ChzzkChatRanker.exe"
Copy-Item -LiteralPath $stagedExecutable -Destination $appExecutable -Force
$smokeProcess = Start-Process `
  -FilePath $appExecutable `
  -ArgumentList "--smoke-settings" `
  -WindowStyle Hidden `
  -PassThru

if (-not $smokeProcess.WaitForExit(30000)) {
  $smokeProcess.Kill()
  throw "설정 창 UI 스모크 테스트 시간 초과"
}

if ($smokeProcess.ExitCode -ne 0) {
  throw "설정 창 UI 스모크 테스트 실패 (ExitCode: $($smokeProcess.ExitCode))"
}

Write-Host "완료: $outputDirectory\ChzzkChatRanker.exe"
