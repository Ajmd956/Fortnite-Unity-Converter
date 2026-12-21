$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$app = Split-Path -Parent $here

$dotnetExe = $null
$localDotnet = Join-Path $here '.dotnet'
function Test-Sdk($exe) {
    if (-not $exe) { return $false }
    try {
        foreach ($line in (& $exe --list-sdks)) {
            if ($line -match '^(\d+)\.' -and [int]$Matches[1] -ge 10) { return $true }
        }
    } catch {}
    return $false
}
$cmd = Get-Command dotnet -ErrorAction SilentlyContinue
if ($cmd -and (Test-Sdk $cmd.Source)) { $dotnetExe = $cmd.Source }
if (-not $dotnetExe) {
    $localExe = Join-Path $localDotnet 'dotnet.exe'
    if (-not (Test-Sdk $localExe)) {
        try {
            $script = Join-Path $env:TEMP 'dotnet-install.ps1'
            Invoke-WebRequest -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $script -UseBasicParsing
            & powershell -NoProfile -ExecutionPolicy Bypass -File $script -Channel 10.0 -InstallDir $localDotnet -NoPath | Out-Null
        } catch {}
    }
    if (Test-Sdk $localExe) { $dotnetExe = $localExe }
}
if (-not $dotnetExe) {
    Write-Output 'The .NET 10 SDK was not found'
    exit 10
}
$env:DOTNET_ROOT = Split-Path -Parent $dotnetExe

function Get-WebFile($uri, $outFile) {
    $lastError = $null
    for ($attempt = 1; $attempt -le 5; $attempt++) {
        try {
            if (Test-Path -LiteralPath $outFile) { Remove-Item -LiteralPath $outFile -Force }
            Invoke-WebRequest -Uri $uri -OutFile $outFile -UseBasicParsing -TimeoutSec 180
            return
        } catch {
            $lastError = $_
            Write-Output ('Download attempt ' + $attempt + ' of 5 failed: ' + $_.Exception.Message)
            if ($attempt -lt 5) { Start-Sleep -Seconds (5 * $attempt) }
        }
    }
    throw $lastError
}

$cuePin = 'bd2dc090b490f8ac60441796a756c35ec3f65882'
$source = Join-Path $here 'CUE4Parse'
$pinFile = Join-Path $source '.pinned-commit'
$haveSource = Test-Path -LiteralPath (Join-Path $source 'CUE4Parse\CUE4Parse.csproj')
$havePin = $haveSource -and (Test-Path -LiteralPath $pinFile) -and (([System.IO.File]::ReadAllText($pinFile)).Trim() -eq $cuePin)
if (-not $havePin) {
    $zip = Join-Path $env:TEMP 'cue4parse_source.zip'
    $extract = Join-Path $env:TEMP 'cue4parse_source'
    if (Test-Path -LiteralPath $extract) { Remove-Item -LiteralPath $extract -Recurse -Force }
    Get-WebFile "https://github.com/h4lfheart/CUE4Parse/archive/$cuePin.zip" $zip
    Expand-Archive -LiteralPath $zip -DestinationPath $extract -Force
    $inner = Get-ChildItem -LiteralPath $extract -Directory | Select-Object -First 1
    if (Test-Path -LiteralPath $source) { Remove-Item -LiteralPath $source -Recurse -Force }
    Move-Item -LiteralPath $inner.FullName -Destination $source
    [System.IO.File]::WriteAllText($pinFile, $cuePin)
    Remove-Item -LiteralPath $zip -Force
    Remove-Item -LiteralPath $extract -Recurse -Force
}

function Get-GitHubSource($repo, $sha, $dest) {
    $zipPath = Join-Path $env:TEMP ('src_' + $sha + '.zip')
    $tmpDir = Join-Path $env:TEMP ('src_' + $sha)
    if (Test-Path -LiteralPath $tmpDir) { Remove-Item -LiteralPath $tmpDir -Recurse -Force }
    Get-WebFile "https://github.com/$repo/archive/$sha.zip" $zipPath
    Expand-Archive -LiteralPath $zipPath -DestinationPath $tmpDir -Force
    $innerDir = Get-ChildItem -LiteralPath $tmpDir -Directory | Select-Object -First 1
    if (Test-Path -LiteralPath $dest) { Remove-Item -LiteralPath $dest -Recurse -Force }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dest) | Out-Null
    Move-Item -LiteralPath $innerDir.FullName -Destination $dest
    Remove-Item -LiteralPath $zipPath -Force
    Remove-Item -LiteralPath $tmpDir -Recurse -Force
}

# GitHub source zips leave out git submodules. Without the ACL sources the native library still builds, but it has no
# nReadACLData, so every animation fails with "Entry point was not found". These are the commits the pinned CUE4Parse points at.
$aclPin = '414689d5cff4286a7898487a46dc5e48005d38da'
$rtmPin = 'd7982f2b2524feeb322f424b29cf43df30b5d5b7'
$aclDir = Join-Path $source 'CUE4Parse-Natives\ACL\external\acl'
$rtmDir = Join-Path $aclDir 'external\rtm'
$aclPinFile = Join-Path $aclDir '.pinned-commit'
$haveAcl = (Test-Path -LiteralPath (Join-Path $aclDir 'includes\acl')) -and (Test-Path -LiteralPath (Join-Path $rtmDir 'includes\rtm')) -and (Test-Path -LiteralPath $aclPinFile) -and (([System.IO.File]::ReadAllText($aclPinFile)).Trim() -eq ($aclPin + '+' + $rtmPin))
if (-not $haveAcl) {
    Get-GitHubSource 'nfrechette/acl' $aclPin $aclDir
    Get-GitHubSource 'nfrechette/rtm' $rtmPin $rtmDir
    [System.IO.File]::WriteAllText($aclPinFile, ($aclPin + '+' + $rtmPin))
}

$utf8 = New-Object System.Text.UTF8Encoding($false)
$skeletalSource = Join-Path $source 'CUE4Parse\UE4\Assets\Exports\SkeletalMesh\USkeletalMesh.cs'
if (Test-Path -LiteralPath $skeletalSource) {
    $skeletalText = [System.IO.File]::ReadAllText($skeletalSource)
    $naniteRead = 'NaniteResources = new FNaniteResources(Ar);'
    $naniteOld = 'try { NaniteResources = new FNaniteResources(Ar); } catch (Exception) { NaniteResources = null; }'
    $naniteSafe = 'try { NaniteResources = new FNaniteResources(Ar); } catch (Exception) { NaniteResources = null; Ar.Position = validPos; return; }'
    if ($skeletalText.Contains($naniteOld)) {
        $skeletalText = $skeletalText.Replace($naniteOld, $naniteSafe)
    } elseif ($skeletalText.Contains($naniteRead) -and -not $skeletalText.Contains($naniteSafe)) {
        $skeletalText = $skeletalText.Replace($naniteRead, $naniteSafe)
    }
    $lodRead = 'LODModels = Ar.ReadArray(() => new FStaticLODModel(Ar, bHasVertexColors));'
    $lodTrace = '{ var lodCount = Ar.Read<int>(); LODModels = new FStaticLODModel[lodCount]; for (var lodIndex = 0; lodIndex < lodCount; lodIndex++) { var lodStart = Ar.Position; try { LODModels[lodIndex] = new FStaticLODModel(Ar, bHasVertexColors); } catch (Exception lodError) { throw new InvalidDataException("LOD " + lodIndex + " of " + lodCount + " failed (game=" + Ar.Game + ", started at " + lodStart + ", stopped at " + Ar.Position + ", file size " + Ar.Length + "): " + lodError.GetType().Name + ": " + lodError.Message + " | " + string.Join(" <- ", (lodError.StackTrace ?? "").Split((char) 10).Take(8).Select(x => x.Trim())), lodError); } } }'
    if ($skeletalText.Contains($lodRead) -and -not $skeletalText.Contains('lodStart')) {
        $skeletalText = $skeletalText.Replace($lodRead, $lodTrace)
    }
    [System.IO.File]::WriteAllText($skeletalSource, $skeletalText, $utf8)
}

$lodSource = Join-Path $source 'CUE4Parse\UE4\Assets\Exports\SkeletalMesh\FStaticLODModel.cs'
if (Test-Path -LiteralPath $lodSource) {
    $lodText = [System.IO.File]::ReadAllText($lodSource)
    $vertLine = 'VertexBufferGPUSkin.VertsFloat = new FGPUVertFloat[NumVertices];'
    $vertCheck = 'if (positionVertexBuffer.Verts.Length < NumVertices || skinWeightVertexBuffer.Weights.Length < NumVertices || staticMeshVertexBuffer.UV.Length < NumVertices) throw new InvalidDataException("vertex buffers do not match: NumVertices=" + NumVertices + " positions=" + positionVertexBuffer.Verts.Length + " skinWeights=" + skinWeightVertexBuffer.Weights.Length + " uvs=" + staticMeshVertexBuffer.UV.Length + " texCoords=" + staticMeshVertexBuffer.NumTexCoords);' + "`n" + '        ' + $vertLine
    if ($lodText.Contains($vertLine) -and -not $lodText.Contains('vertex buffers do not match')) {
        [System.IO.File]::WriteAllText($lodSource, $lodText.Replace($vertLine, $vertCheck), $utf8)
    }
}

# GPU Niagara emitters: keep their cooked shaders and read where each data interface's parameters sit (from Material Porter)
$niagaraDir = Join-Path $source 'CUE4Parse\UE4\Assets\Exports\Niagara'
Copy-Item -LiteralPath (Join-Path $here 'cue4parse-patches\UNiagaraScript.cs') -Destination (Join-Path $niagaraDir 'UNiagaraScript.cs') -Force
Copy-Item -LiteralPath (Join-Path $here 'cue4parse-patches\FNiagaraShaderMapContent.cs') -Destination (Join-Path $niagaraDir 'NiagaraShader\FNiagaraShaderMapContent.cs') -Force
$mapSource = Join-Path $source 'CUE4Parse\UE4\Assets\Exports\Material\MaterialResourceTypes.cs'
$mapText = [System.IO.File]::ReadAllText($mapSource)
if (-not $mapText.Contains('NiagaraDataInterfaceOffsets')) {
    $edits = @(
        @('Shaders = Ar.ReadArrayOfPtrs(() => new FShader(Ar));', 'Shaders = Ar.ReadArrayOfPtrs(() => ReadShader(Ar));'),
        @('public FShaderParameterMapInfo ParameterMapInfo;', ('public FShaderParameterMapInfo ParameterMapInfo;' + "`n" + '    public uint[]? NiagaraDataInterfaceOffsets;'))
    )
    foreach ($edit in $edits) {
        if (-not $mapText.Contains($edit[0])) { Write-Output ('CUE4Parse changed, cannot patch: ' + $edit[0]); exit 1 }
    }
    $mapText = $mapText.Replace($edits[0][0], $edits[0][1]).Replace($edits[1][0], $edits[1][1])
    $virtual = '$1' + "`n" + '    protected virtual FShader ReadShader(FMemoryImageArchive Ar) => new FShader(Ar);'
    $mapText = ([regex]'(public class FShaderMapContent\b[^{]*\{)').Replace($mapText, $virtual, 1)
    [System.IO.File]::WriteAllText($mapSource, $mapText, $utf8)
}

$out = Join-Path $app 'engine\bin'
& $dotnetExe publish (Join-Path $here 'FileLister\FileLister.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=false -p:GenerateDocumentationFile=false -p:SatelliteResourceLanguages=en --nologo -v:q -maxcpucount -p:DebugType=embedded -o $out
if ($LASTEXITCODE -ne 0) { exit 1 }
if (-not (Test-Path -LiteralPath (Join-Path $out 'FortniteFileLister.exe'))) { exit 1 }
$nativeDll = Join-Path $source 'CUE4Parse-Natives\bin\Release\CUE4Parse-Natives.dll'
if (-not (Test-Path -LiteralPath $nativeDll)) {
    Write-Output 'The native animation library was not built. CMake and the Visual Studio C++ tools are needed.'
    exit 1
}
$nativeText = [System.Text.Encoding]::ASCII.GetString([System.IO.File]::ReadAllBytes($nativeDll))
if (-not $nativeText.Contains('nReadACLData')) {
    Write-Output 'The native animation library is missing nReadACLData, so animations would not play.'
    exit 1
}
exit 0
