$ErrorActionPreference = "Stop"
$projectRoot = $PSScriptRoot
$appProject = Join-Path $projectRoot "src\ChzzkChatRanker\ChzzkChatRanker.csproj"
$outputDirectory = Join-Path $projectRoot "dist"

dotnet publish $appProject `
  --configuration Release `
  --runtime win-x64 `
  --self-contained true `
  --output $outputDirectory `
  -p:PublishSingleFile=true `
  -p:EnableCompressionInSingleFile=true `
  -p:DebugType=None `
  -p:DebugSymbols=false

Write-Host "완료: $outputDirectory\ChzzkChatRanker.exe"
