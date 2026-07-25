$ErrorActionPreference = "Stop"
$projectRoot = [System.IO.Path]::GetFullPath($PSScriptRoot)
$appProject = Join-Path $projectRoot "src\ChzzkChatRanker\ChzzkChatRanker.csproj"
$outputDirectory = Join-Path $projectRoot "dist"

$resolvedOutputDirectory = [System.IO.Path]::GetFullPath($outputDirectory)
if ((Split-Path -Parent $resolvedOutputDirectory) -ne $projectRoot -or
    (Split-Path -Leaf $resolvedOutputDirectory) -ne "dist") {
  throw "안전하지 않은 출력 경로: $resolvedOutputDirectory"
}

if (Test-Path -LiteralPath $resolvedOutputDirectory) {
  Remove-Item -LiteralPath $resolvedOutputDirectory -Recurse -Force
}

dotnet publish $appProject `
  --configuration Release `
  --runtime win-x64 `
  --self-contained true `
  --output $outputDirectory `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:DebugType=None `
  -p:DebugSymbols=false

if ($LASTEXITCODE -ne 0) {
  throw "dotnet publish 실패 (ExitCode: $LASTEXITCODE)"
}

$appExecutable = Join-Path $outputDirectory "ChzzkChatRanker.exe"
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
