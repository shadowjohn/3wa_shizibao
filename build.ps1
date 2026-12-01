$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$cache = Join-Path $PSScriptRoot 'model-cache'
$out = Join-Path $PSScriptRoot 'artifacts\win-x64'
$stage = Join-Path $PSScriptRoot 'obj\shizibao-publish'
$base = 'https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0'
$models = @(
  @('PP-OCRv6_det_tiny.onnx','onnx/PP-OCRv6/det/PP-OCRv6_det_tiny.onnx','f42c0fbd294d95eac1a550e131b277dac97462c8025fa4b6c3cec1b7894bd3d5'),
  @('PP-OCRv6_rec_tiny.onnx','onnx/PP-OCRv6/rec/PP-OCRv6_rec_tiny.onnx','e16e242de5937ad92609223f19bc2aff3727ee40b095f996907c24749bad251b'),
  @('ppocrv6_tiny_dict.txt','paddle/PP-OCRv6/rec/PP-OCRv6_rec_tiny/ppocrv6_tiny_dict.txt','c5cbe34ef40c29c4df07ed012bf96569cb69a2d2a01a07027e9f13cb832bd9cd')
)
function Is-Pinned($path,$hash) {
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { return $false }
    $stream = [IO.File]::OpenRead($path)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','') -eq $hash) }
    finally { $sha.Dispose(); $stream.Dispose() }
}
New-Item -ItemType Directory -Path $cache -Force | Out-Null
foreach ($entry in $models) {
    $model = Join-Path $cache $entry[0]
    if (!(Is-Pinned $model $entry[2])) {
        $tmp = "$model.download"
        curl.exe -fLsS --retry 2 --max-time 90 "$base/$($entry[1])" -o $tmp
        if ($LASTEXITCODE -ne 0 -or !(Is-Pinned $tmp $entry[2])) { throw "Download or checksum failed: $($entry[0])" }
        Move-Item -LiteralPath $tmp -Destination $model -Force
    }
}
dotnet restore Shizibao.csproj -r win-x64 --locked-mode -p:SelfContained=true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
if ($LASTEXITCODE) { exit $LASTEXITCODE }
dotnet publish Shizibao.csproj -c Release -r win-x64 --no-restore --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $stage
if ($LASTEXITCODE) { exit $LASTEXITCODE }
$v5 = Join-Path $out 'models\v5'
$v6 = Join-Path $out 'models\v6'
New-Item -ItemType Directory -Path $v5,$v6 -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $stage 'shizibao.exe') -Destination $out -Force
Copy-Item -LiteralPath (Join-Path $stage 'models\v5\ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx') -Destination $v5 -Force
foreach ($entry in $models) { Copy-Item -LiteralPath (Join-Path $cache $entry[0]) -Destination $v6 -Force }
Write-Host "Ready: $out\shizibao.exe"
