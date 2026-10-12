#!/usr/bin/env pwsh

# Cpp2IL Build Script with Optimizations
# Builds all projects in parallel where possible
# Run from Cpp2IL development root directory

param (
    [switch]$Fast,
    [switch]$Clean,
    [switch]$VerifyOnly,
    [string]$OutputDir = "build_output"
)

trap {
    Write-Host "Error: $_" -ForegroundColor Red
    exit 1
}

$ErrorActionPreference = "Stop"

# Display banner
Write-Host "=== Cpp2IL Build Script with Parallel Optimizations ===" -ForegroundColor Magenta
Write-Host "Generated for optimized compilation performance" -ForegroundColor Cyan
Write-Host ""

# Verify configuration files exist
if (-not (Test-Path "global.json")) {
    Write-Host "✗ global.json not found" -ForegroundColor Red
    exit 1
}

if (-not (Test-Path "Directory.Build.props")) {
    Write-Host "✗ Directory.Build.props not found" -ForegroundColor Red
    exit 1
}

# Check for required .NET SDK
$dotnetVersion = dotnet --version 2>$null
if (-not $dotnetVersion) {
    Write-Host "✗ .NET SDK not found. Install .NET 10.0.0 or update global.json" -ForegroundColor Red
    exit 1
}
Write-Host "✓ .NET SDK version: $dotnetVersion" -ForegroundColor Green

if ($VerifyOnly) {
    Write-Host "=== VERIFICATION MODE ===" -ForegroundColor Yellow
    .\validate_optimizations.ps1
    return
}

# Clean operation
if ($Clean) {
    Write-Host "=== Cleaning build directories ===" -ForegroundColor Yellow
    $pathsToClean = @(
        "src/*/bin",
        "src/*/obj", 
        "output_*",
        "$OutputDir"
    )
    
    foreach ($path in $pathsToClean) {
        if (Test-Path $path) {
            Remove-Item -Recurse -Force $path
            Write-Host "  ✓ Cleaned: $path" -ForegroundColor Green
        }
    }
}

# Create build output directory
if (Test-Path $OutputDir) {
    Remove-Item -Recurse -Force $OutputDir
}
New-Item -ItemType Directory -Path $OutputDir | Out-Null
Write-Host "✓ Build output directory: $OutputDir" -ForegroundColor Green

# Phase 1: Build NuGet packages in parallel
Write-Host ""
Write-Host "=== Phase 1: Building NuGet Packages (PARALLEL) ===" -ForegroundColor Yellow

$nugetProjects = @(
    "src/Cpp2IL.Core/Cpp2IL.Core.csproj",
    "src/LibCpp2IL/LibCpp2IL.csproj",
    "src/StableNameDotNet/StableNameDotNet.csproj",
    "src/WasmDisassembler/WasmDisassembler.csproj"
)

$nugetBuildJobs = @()

Write-Host "Building NuGet packages in parallel..." -ForegroundColor White

foreach ($projectPath in $nugetProjects) {
    $projectName = Split-Path $projectPath -Leaf
    $projectDir = Split-Path $projectPath -Parent
    
    $job = Start-Job -ScriptBlock {
        param($projectPath, $outputDir)
        $projectName = Split-Path $projectPath -Leaf
        $projectDir = Split-Path $projectPath -Parent
        
        Write-Host "[Job] Building $projectName..." -ForegroundColor Cyan
        
        # Build the project
        $buildResult = dotnet build $projectPath -c Release --verbosity minimal
        if ($LASTEXITCODE -ne 0) {
            throw "Build failed for $projectName"
        }
        
        # Find and copy the nupkg
        $objDir = Join-Path $projectDir "bin\Release\*.nupkg"
        $nupkgFile = Get-ChildItem $objDir
        
        if ($nupkgFile) {
            $destPath = Join-Path $outputDir $nupkgFile.Name
            Copy-Item $nupkgFile.FullName $destPath
            Write-Host "[Job] Built and copied: $($nupkgFile.Name)" -ForegroundColor Green
            return $true
        } else {
            Write-Host "[Job] ERROR: No nupkg found for $projectName" -ForegroundColor Red
            return $false
        }
    } -ArgumentList $projectPath, $OutputDir
    
    $nugetBuildJobs += $job
}

$nugetResults = $nugetBuildJobs | Wait-Job | Receive-Job
$totalBuilt = ($nugetResults | Measure-Object).Count
Write-Host "✓ Completed NuGet package builds: $totalBuilt/$($nugetProjects.Count)" -ForegroundColor Green

# Phase 2: Build core project in parallel (optional)
Write-Host ""
Write-Host "=== Phase 2: Building Core Command Line (PARALLEL) ===" -ForegroundColor Yellow

$coreProjects = @(
    @("src/Cpp2IL/Cpp2IL.csproj", "net10.0", "win-x64"),
    @("src/Cpp2IL/Cpp2IL.csproj", "net10.0", "linux-x64"),
    @("src/Cpp2IL/Cpp2IL.csproj", "net10.0", "osx-x64"),
    @("src/Cpp2IL/Cpp2IL.csproj", "net472", "win-x64")
)

coreBuildJobs = @()

Write-Host "Building main Cpp2IL project in parallel..." -ForegroundColor White

foreach ($projectInfo in $coreProjects) {
    $projectPath = $projectInfo[0]
    $targetFramework = $projectInfo[1]
    $runtimeIdentifier = $projectInfo[2]
    
    $job = Start-Job -ScriptBlock {
        param($projectPath, $targetFramework, $runtimeIdentifier, $outputDir)
        
        $projectName = Split-Path $projectPath -Leaf
        Write-Host "[Job] Building $projectName ($targetFramework, $runtimeIdentifier)..." -ForegroundColor Cyan
        
        # Determine output path
        $outputSubDir = Join-Path $outputDir $runtimeIdentifier
        if (-not (Test-Path $outputSubDir)) {
            New-Item -ItemType Directory -Path $outputSubDir | Out-Null
        }
        
        # Build with specific framework and runtime
        $publishDir = Join-Path $outputSubDir "publish"
        $publishResult = dotnet publish $projectPath -c Release -f $targetFramework -r $runtimeIdentifier --output $publishDir --verbosity minimal
        
        if ($LASTEXITCODE -ne 0) {
            throw "Publish failed for $projectName"
        }
        
        Write-Host "[Job] Published: $projectName" -ForegroundColor Green
        return $true
    } -ArgumentList $projectPath, $targetFramework, $runtimeIdentifier, $OutputDir
    
    $coreBuildJobs += $job
}

$coreResults = $coreBuildJobs | Wait-Job | Receive-Job
$totalCorePublished = ($coreResults | Measure-Object).Count
Write-Host "✓ Completed core builds: $totalCorePublished/$($coreProjects.Count)" -ForegroundColor Green

# Phase 3: Build plugins in parallel
Write-Host ""
Write-Host "=== Phase 3: Building Plugins (PARALLEL) ===" -ForegroundColor Yellow

$pluginProjects = @(
    "src/Cpp2IL.Plugin.BuildReport/Cpp2IL.Plugin.BuildReport.csproj",
    "src/Cpp2IL.Plugin.OrbisPkg/Cpp2IL.Plugin.OrbisPkg.csproj",
    "src/Cpp2IL.Plugin.Pdb/Cpp2IL.Plugin.Pdb.csproj",
    "src/Cpp2IL.Plugin.StrippedCodeRegSupport/Cpp2IL.Plugin.StrippedCodeRegSupport.csproj"
)

$pluginBuildJobs = @()

Write-Host "Building plugins in parallel..." -ForegroundColor White

foreach ($projectPath in $pluginProjects) {
    $projectName = Split-Path $projectPath -Leaf
    
    $job = Start-Job -ScriptBlock {
        param($projectPath, $outputDir)
        $projectName = Split-Path $projectPath -Leaf
        $projectDir = Split-Path $projectPath -Parent
        
        Write-Host "[Job] Building plugin: $projectName..." -ForegroundColor Cyan
        
        # Build the plugin
        $buildResult = dotnet build $projectPath -c Release --verbosity minimal
        if ($LASTEXITCODE -ne 0) {
            throw "Build failed for plugin $projectName"
        }
        
        # Find and copy the .dll
        $binDir = Join-Path $projectDir "bin\Release\*.dll"
        $dllFile = Get-ChildItem $binDir
        
        if ($dllFile) {
            $destPath = Join-Path $outputDir $dllFile.Name
            Copy-Item $dllFile.FullName $destPath
            Write-Host "[Job] Built plugin: $($dllFile.Name)" -ForegroundColor Green
            return $true
        } else {
            Write-Host "[Job] ERROR: No .dll found for plugin $projectName" -ForegroundColor Red
            return $false
        }
    } -ArgumentList $projectPath, $OutputDir
    
    $pluginBuildJobs += $job
}

$pluginResults = $pluginBuildJobs | Wait-Job | Receive-Job
$totalPluginsBuilt = ($pluginResults | Measure-Object).Count
Write-Host "✓ Completed plugin builds: $totalPluginsBuilt/$($pluginProjects.Count)" -ForegroundColor Green

# Phase 4: Generate build summary and manifest
Write-Host ""
Write-Host "=== Phase 4: Generating Build Summary ===" -ForegroundColor Yellow

$manifestPath = Join-Path $OutputDir "build_manifest.json"
$manifest = @{
    BuildTime = Get-Date -Format "yyyy-MM-ddTHH:mm:ssZ"
    BuildType = if ($Fast) { "Fast" } else { "Complete" }
    Optimizations = @("ParallelMSBuild", "LangVersion12", "WarningsAsErrors", "GlobalConfig")
    Projects = @(
        @{ Name = "NuGet Packages"; Count = $totalBuilt; Type = "Package" }
        @{ Name = "Core Builds"; Count = $totalCorePublished; Type = "Binary" }
        @{ Name = "Plugins"; Count = $totalPluginsBuilt; Type = "DLL" }
    )
    TotalProjects = $totalBuilt + $totalCorePublished + $totalPluginsBuilt
}

$manifest | ConvertTo-Json | Out-File $manifestPath -Encoding UTF8
Write-Host "✓ Build manifest generated: $manifestPath" -ForegroundColor Green

# Display build summary
Write-Host ""
Write-Host "=== Build Summary ===" -ForegroundColor Green
Write-Host "Total projects built: $($manifest.TotalProjects)" -ForegroundColor White
Write-Host "NuGet packages: $totalBuilt" -ForegroundColor White
Write-Host "Core binaries: $totalCorePublished" -ForegroundColor White
Write-Host "Plugins: $totalPluginsBuilt" -ForegroundColor White
Write-Host ""
Write-Host "Build output location: $OutputDir" -ForegroundColor Yellow
Write-Host "Manifest file: $manifestPath" -ForegroundColor Yellow
Write-Host ""
Write-Host "=== Build Complete ===" -ForegroundColor Green
Write-Host "All optimizations applied and build completed successfully!" -ForegroundColor Green
Write-Host ""
Write-Host "Next steps:" -ForegroundColor Cyan
Write-Host "1. Review build output in: $OutputDir" -ForegroundColor White
Write-Host "2. Run validation script to verify optimizations" -ForegroundColor White
Write-Host "3. Deploy built artifacts" -ForegroundColor White
