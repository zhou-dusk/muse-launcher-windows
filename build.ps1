# Windows 正式包与轻量升级包构建。不自动执行 git 提交、推送或发布。
# -SkipTests：CI 已在独立 job 跑过 Core 测试时跳过，避免重复（本地打包不要加）
param([switch]$RunWindowsSmoke, [switch]$SkipTests)
$ErrorActionPreference = "Stop"
Push-Location $PSScriptRoot
try {
    [xml]$csproj = Get-Content "src/MuseLauncher/MuseLauncher.csproj" -Encoding UTF8
    $version = ($csproj.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
    if (-not $version) { throw "无法从 MuseLauncher.csproj 读取 Version" }

    $outDir = "publish/MuseLauncher-win-x64-v$version"
    $fullZip = "publish/MuseLauncher-win-x64-v$version.zip"
    $patchZip = "publish/MuseLauncher-win-x64-v$version-patch.zip"
    $patchStage = "publish/.patch-stage-v$version"

    if ($SkipTests) {
        Write-Warning "已跳过 Core 回归测试（-SkipTests，仅限 CI 独立 job 已跑过时使用）"
    } else {
        Write-Host "== Core + loopback 协议回归 ==" -ForegroundColor Cyan
        dotnet test tests/MuseLauncher.Core.Tests -c Release
        if ($LASTEXITCODE -ne 0) { throw "回归测试失败，停止打包" }
    }

    Write-Host "== 编译 Windows WebView2 冒烟入口 ==" -ForegroundColor Cyan
    dotnet build tests/MuseLauncher.WindowsSmoke -c Release
    if ($LASTEXITCODE -ne 0) { throw "Windows 冒烟入口编译失败" }
    if ($RunWindowsSmoke) {
        dotnet run --project tests/MuseLauncher.WindowsSmoke -c Release --no-build
        if ($LASTEXITCODE -ne 0) { throw "Windows 冒烟测试失败，停止打包" }
    } else {
        Write-Warning "未运行 Windows WebView2 冒烟测试"
    }

    Write-Host "== 自包含完整包 (v$version) ==" -ForegroundColor Cyan
    if (Test-Path $outDir) { Remove-Item -LiteralPath $outDir -Recurse -Force }
    dotnet publish src/MuseLauncher -c Release -r win-x64 --self-contained true -o $outDir
    if ($LASTEXITCODE -ne 0) { throw "发布构建失败" }
    # 包体积裁剪兜底：发布包不带 pdb 与第三方文档 xml（csproj 已配 DebugType=none 与删 xml，此处再清一遍）
    Get-ChildItem -LiteralPath $outDir -File | Where-Object { $_.Extension -in @(".pdb", ".xml") } | Remove-Item -Force
    if (Test-Path $fullZip) { throw "完整发布包已存在，请另存或确认后手动移除：$fullZip" }
    if (Test-Path $patchZip) { throw "升级包已存在，请另存或确认后手动移除：$patchZip" }
    Compress-Archive -Path $outDir -DestinationPath $fullZip

    Write-Host "== 轻量升级包 (v$version-patch) ==" -ForegroundColor Cyan
    $patchNames = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    @(
        "MuseLauncher.exe",
        "MuseLauncher.dll",
        "MuseLauncher.Core.dll",
        "MuseLauncher.deps.json",
        "MuseLauncher.runtimeconfig.json"
    ) | ForEach-Object { [void]$patchNames.Add($_) }

    $depsPath = Join-Path $outDir "MuseLauncher.deps.json"
    if (Test-Path $depsPath) {
        $deps = Get-Content -LiteralPath $depsPath -Raw -Encoding UTF8 | ConvertFrom-Json
        foreach ($targetProp in $deps.targets.PSObject.Properties) {
            if (-not $targetProp.Value) { continue }
            foreach ($pkgProp in $targetProp.Value.PSObject.Properties) {
                if ($pkgProp.Name -like "runtimepack.*") { continue }
                foreach ($sectionName in @("runtime", "native")) {
                    $section = $pkgProp.Value.PSObject.Properties[$sectionName]
                    if ($section -and $section.Value) {
                        foreach ($assetProp in $section.Value.PSObject.Properties) {
                            $leaf = [System.IO.Path]::GetFileName($assetProp.Name.Replace('\', '/'))
                            if ($leaf) { [void]$patchNames.Add($leaf) }
                        }
                    }
                }
            }
        }
    }

    if (Test-Path $patchStage) { Remove-Item -LiteralPath $patchStage -Recurse -Force }
    New-Item -ItemType Directory -Path $patchStage -Force | Out-Null

    $manifestFiles = New-Object System.Collections.Generic.List[object]
    foreach ($name in ($patchNames | Sort-Object)) {
        $src = Join-Path $outDir $name
        if (-not (Test-Path -LiteralPath $src)) { continue }
        Copy-Item -LiteralPath $src -Destination (Join-Path $patchStage $name) -Force
        $item = Get-Item -LiteralPath $src
        $hash = (Get-FileHash -LiteralPath $src -Algorithm SHA256).Hash.ToLowerInvariant()
        $manifestFiles.Add([ordered]@{
            path = $name
            sha256 = $hash
            size = $item.Length
        })
    }

    $manifest = [ordered]@{
        schemaVersion = 1
        kind = "patch"
        version = $version
        runtimeFramework = "net8.0"
        entryExecutable = "MuseLauncher.exe"
        files = $manifestFiles
    }
    $manifestJson = $manifest | ConvertTo-Json -Depth 5
    [System.IO.File]::WriteAllText(
        (Join-Path $patchStage "update-manifest.json"),
        $manifestJson,
        (New-Object System.Text.UTF8Encoding($false))
    )

    Compress-Archive -Path (Join-Path $patchStage "*") -DestinationPath $patchZip
    Remove-Item -LiteralPath $patchStage -Recurse -Force -ErrorAction SilentlyContinue

    # 产物哈希与版本号落盘：本地核对与 CI 建 Release 共用同一来源，避免两处逻辑漂移
    foreach ($zip in @($fullZip, $patchZip)) {
        $zipHash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
        $zipName = [System.IO.Path]::GetFileName($zip)
        [System.IO.File]::WriteAllText(
            "$zip.sha256",
            "$zipHash  $zipName`n",
            (New-Object System.Text.UTF8Encoding($false))
        )
        Write-Host "SHA-256 $zipName  $zipHash"
    }
    [System.IO.File]::WriteAllText(
        "publish/version.txt",
        "$version`n",
        (New-Object System.Text.UTF8Encoding($false))
    )

    Write-Host "完成完整包：$fullZip" -ForegroundColor Green
    Write-Host "完成升级包：$patchZip（共 $($manifestFiles.Count) 个文件）" -ForegroundColor Green
} finally {
    Pop-Location
}
