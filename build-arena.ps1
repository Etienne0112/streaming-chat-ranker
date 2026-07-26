$ErrorActionPreference = "Stop"
$projectRoot = [System.IO.Path]::GetFullPath($PSScriptRoot)
$appProject = Join-Path $projectRoot "src\ChzzkBattleArena\ChzzkBattleArena.csproj"
$outputDirectory = Join-Path $projectRoot "dist-arena"

$resolvedOutputDirectory = [System.IO.Path]::GetFullPath($outputDirectory)
if ((Split-Path -Parent $resolvedOutputDirectory) -ne $projectRoot -or
    (Split-Path -Leaf $resolvedOutputDirectory) -ne "dist-arena") {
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

$appExecutable = Join-Path $outputDirectory "ChzzkBattleArena.exe"

function Invoke-ArenaSmokeTest {
  param(
    [Parameter(Mandatory = $true)]
    [string] $Argument,
    [Parameter(Mandatory = $true)]
    [string] $Label
  )

  $smokeProcess = Start-Process `
    -FilePath $appExecutable `
    -ArgumentList $Argument `
    -WindowStyle Hidden `
    -PassThru

  if (-not $smokeProcess.WaitForExit(30000)) {
    $smokeProcess.Kill()
    throw "$Label 시간 초과"
  }

  if ($smokeProcess.ExitCode -ne 0) {
    $failureLog = Join-Path ([System.IO.Path]::GetTempPath()) "chzzk-arena-overlay-smoke-error.txt"
    if (Test-Path -LiteralPath $failureLog) {
      Write-Warning (Get-Content -LiteralPath $failureLog -Raw)
    }
    throw "$Label 실패 (ExitCode: $($smokeProcess.ExitCode))"
  }
}

Invoke-ArenaSmokeTest "--smoke-settings" "아레나 설정 창 UI 스모크 테스트"
Invoke-ArenaSmokeTest "--smoke-main" "아레나 메인 창 UI 스모크 테스트"
Invoke-ArenaSmokeTest "--smoke-overlay" "아레나 OBS 서버 스모크 테스트"

Write-Host "완료: $outputDirectory\ChzzkBattleArena.exe"
