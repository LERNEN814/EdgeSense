#requires -version 5.1
<#
.SYNOPSIS
    Downloads the optional EdgeSense AI assets (models + llama.cpp runtime) into a portable root.

.DESCRIPTION
    Asset URLs and SHA-256 digests are taken verbatim from the EdgeSense asset catalogs
    (OcrModelManager, BgmModelManager, EmbeddingModelManager, LocalLlmAssetManager), so the
    installed tree matches what the app itself downloads, including the
    ".verified.sha256" / ".runtime-verified.<id>.sha256" marker semantics.

    Hashing, zip extraction and file IO use .NET APIs directly: this script must run in
    environments where the PowerShell module path is unusual (Get-FileHash / Expand-Archive
    are not guaranteed to autoload).

.PARAMETER Root
    Portable root directory (must contain edgesense.root).

.PARAMETER Small
    OCR (PP-OCRv4), BGM vocal separation (UVR-MDX-NET), semantic embedding (bge-small-zh) ~ 122 MB.

.PARAMETER Llm
    Local LLM (Qwen3-VL-8B Q4_K_M + mmproj) and llama.cpp CUDA runtime ~ 6.3 GB.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Root,
    [switch]$Small,
    [switch]$Llm
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

[System.Net.ServicePointManager]::SecurityProtocol = [System.Net.SecurityProtocolType]::Tls12

function Get-FileSha256([string]$Path) {
    $alg = [System.Security.Cryptography.SHA256]::Create()
    try {
        $stream = [System.IO.File]::OpenRead($Path)
        try {
            $bytes = $alg.ComputeHash($stream)
        }
        finally {
            $stream.Dispose()
        }
    }
    finally {
        $alg.Dispose()
    }

    return ([System.BitConverter]::ToString($bytes) -replace '-', '').ToLowerInvariant()
}

function Copy-ToTarget([string]$Source, [string]$Target) {
    if ([System.IO.File]::Exists($Target)) {
        [System.IO.File]::SetAttributes($Target, [System.IO.FileAttributes]::Normal)
        [System.IO.File]::Delete($Target)
    }

    [System.IO.File]::Move($Source, $Target)
}

function Read-Text([string]$Path) {
    return [System.IO.File]::ReadAllText($Path).Trim()
}

function Write-Text([string]$Path, [string]$Value) {
    if ([System.IO.File]::Exists($Path)) {
        [System.IO.File]::SetAttributes($Path, [System.IO.FileAttributes]::Normal)
    }

    [System.IO.File]::WriteAllText($Path, $Value, (New-Object System.Text.ASCIIEncoding))
}

function Test-KeepLlamaRuntimeEntry([string]$EntryFullName) {
    $fileName = [System.IO.Path]::GetFileName($EntryFullName)
    if ([string]::IsNullOrWhiteSpace($fileName)) { return $false }
    if ($fileName -ieq 'llama-server.exe' -or $fileName.StartsWith('LICENSE', [System.StringComparison]::OrdinalIgnoreCase)) {
        return $true
    }
    if ($fileName.EndsWith('.dll', [System.StringComparison]::OrdinalIgnoreCase)) {
        return ($fileName -ine 'llama-cli-impl.dll')
    }
    return $false
}

function Expand-Zip([string]$ZipPath, [string]$Destination, [switch]$FilterLlamaRuntime) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $destinationFull = [System.IO.Path]::GetFullPath($Destination).TrimEnd('\')
    [System.IO.Directory]::CreateDirectory($destinationFull) | Out-Null

    $archive = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        foreach ($entry in $archive.Entries) {
            if ([string]::IsNullOrEmpty($entry.Name)) {
                continue
            }

            $target = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($destinationFull, $entry.FullName))
            if (-not $target.StartsWith("$destinationFull\", [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "Unsafe zip entry '$($entry.FullName)' in $ZipPath"
            }

            if ($FilterLlamaRuntime -and -not (Test-KeepLlamaRuntimeEntry $entry.FullName)) {
                continue
            }

            [System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($target)) | Out-Null
            if ([System.IO.File]::Exists($target)) {
                [System.IO.File]::SetAttributes($target, [System.IO.FileAttributes]::Normal)
            }

            [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $true)
        }
    }
    finally {
        $archive.Dispose()
    }
}

function Invoke-Download([string]$Url, [string]$Destination) {
    if ([System.IO.File]::Exists($Destination)) {
        [System.IO.File]::SetAttributes($Destination, [System.IO.FileAttributes]::Normal)
        [System.IO.File]::Delete($Destination)
    }

    $bits = Get-Command Start-BitsTransfer -ErrorAction SilentlyContinue
    if ($null -ne $bits) {
        try {
            Start-BitsTransfer -Source $Url -Destination $Destination -Priority Foreground -ErrorAction Stop
            return
        }
        catch {
            Write-Warning "BITS failed, retrying over plain HTTP: $($_.Exception.Message)"
            if ([System.IO.File]::Exists($Destination)) {
                [System.IO.File]::Delete($Destination)
            }
        }
    }

    $client = New-Object System.Net.WebClient
    try {
        $client.DownloadFile($Url, $Destination)
    }
    finally {
        $client.Dispose()
    }
}

$Root = (Resolve-Path -LiteralPath $Root).Path.TrimEnd('\')
if (-not [System.IO.File]::Exists([System.IO.Path]::Combine($Root, 'edgesense.root'))) {
    Write-Error "Refusing to write assets: '$Root' has no edgesense.root marker."
    exit 2
}

# Keep parity with the app: no temp/cache writes outside the portable root.
$WorkDir = [System.IO.Path]::Combine($Root, 'data\cache\installer')
[System.IO.Directory]::CreateDirectory($WorkDir) | Out-Null
$env:TEMP = $WorkDir
$env:TMP = $WorkDir

$Assets = @(
    # ---- Small models (OCR / BGM / embedding) ----
    @{ Group = 'small'; Kind = 'file'; Dir = 'data\models\ocr'; Name = 'ch_PP-OCRv4_det_infer.onnx'
       Sha = 'd2a7720d45a54257208b1e13e36a8479894cb74155a5efe29462512d42f49da9'
       Url = 'https://huggingface.co/SWHL/RapidOCR/resolve/main/PP-OCRv4/ch_PP-OCRv4_det_infer.onnx' }
    @{ Group = 'small'; Kind = 'file'; Dir = 'data\models\ocr'; Name = 'ch_PP-OCRv4_rec_infer.onnx'
       Sha = '48fc40f24f6d2a207a2b1091d3437eb3cc3eb6b676dc3ef9c37384005483683b'
       Url = 'https://huggingface.co/SWHL/RapidOCR/resolve/main/PP-OCRv4/ch_PP-OCRv4_rec_infer.onnx' }
    @{ Group = 'small'; Kind = 'file'; Dir = 'data\models\ocr'; Name = 'ppocr_keys_v1.txt'
       Sha = 'a1c84d9bdb9ab29043c58896224d32941783eb821629618416dcb08f12886492'
       Url = 'https://raw.githubusercontent.com/PaddlePaddle/PaddleOCR/v2.8.1/ppocr/utils/ppocr_keys_v1.txt' }
    @{ Group = 'small'; Kind = 'file'; Dir = 'data\models\audio'; Name = 'UVR-MDX-NET-Inst_HQ_4.onnx'
       Sha = '3c4b5b9b05090fdf238f38ba5046813982d50e2a652e9cb3324ea79720c3c9c8'
       Url = 'https://huggingface.co/aaatmy/uvr-mdx-net-onnx/resolve/main/UVR-MDX-NET-Inst_HQ_4.onnx' }
    @{ Group = 'small'; Kind = 'file'; Dir = 'data\models\embedding'; Name = 'model.onnx'
       Sha = '60d0fe5eb8d4e251d4b24dff010a2625c10a013503f0d09f625e8a9b0311315f'
       Url = 'https://huggingface.co/Xenova/bge-small-zh-v1.5/resolve/main/onnx/model_fp16.onnx' }
    @{ Group = 'small'; Kind = 'file'; Dir = 'data\models\embedding'; Name = 'vocab.txt'
       Sha = '45bbac6b341c319adc98a532532882e91a9cefc0329aa57bac9ae761c27b291c'
       Url = 'https://huggingface.co/Xenova/bge-small-zh-v1.5/resolve/main/vocab.txt' }

    # ---- Local LLM ----
    @{ Group = 'llm'; Kind = 'file'; Dir = 'data\models\llm'; Name = 'Qwen3VL-8B-Instruct-Q4_K_M.gguf'
       Sha = '67d1659bfe71b89d50b45a4ad1a9e5b997e5bb16ce5da66a6a6167abd569e9e2'
       Url = 'https://huggingface.co/Qwen/Qwen3-VL-8B-Instruct-GGUF/resolve/main/Qwen3VL-8B-Instruct-Q4_K_M.gguf' }
    @{ Group = 'llm'; Kind = 'file'; Dir = 'data\models\llm'; Name = 'mmproj-Qwen3VL-8B-Instruct-Q8_0.gguf'
       Sha = 'c6ba85508d82f42590e6eb77d5340369ab6fecf107a7561d809523d8aa5f3bfd'
       Url = 'https://huggingface.co/Qwen/Qwen3-VL-8B-Instruct-GGUF/resolve/main/mmproj-Qwen3VL-8B-Instruct-Q8_0.gguf' }
    @{ Group = 'llm'; Kind = 'zip'; Dir = 'runtime\llama'; MarkerId = 'llama-server-win'
       Name = 'llama-b12939-bin-win-cuda-13.5-x64.zip'
       Sha = '5886cf4e6b2493620a437b1f0653401458d64c1e54d5c20c0e4e2d4cd9380696'
       Url = 'https://github.com/ggml-org/llama.cpp/releases/download/b12939/llama-b12939-bin-win-cuda-13.5-x64.zip' }
    @{ Group = 'llm'; Kind = 'zip'; Dir = 'runtime\llama'; MarkerId = 'llama-cudart-win'
       Name = 'cudart-llama-bin-win-cuda-13.5-x64.zip'
       Sha = 'c2bf4cc202bfbaaa7a0b75f5082457c3811326947bb216059b72839d844e9cba'
       Url = 'https://github.com/ggml-org/llama.cpp/releases/download/b12939/cudart-llama-bin-win-cuda-13.5-x64.zip' }
)

$selected = @()
if ($Small) { $selected += $Assets | Where-Object { $_.Group -eq 'small' } }
if ($Llm) { $selected += $Assets | Where-Object { $_.Group -eq 'llm' } }
if ($selected.Count -eq 0) {
    Write-Host 'Nothing selected (-Small / -Llm), exiting.'
    exit 0
}

$failed = @()
$skipped = 0
$done = 0

foreach ($asset in $selected) {
    $dir = [System.IO.Path]::Combine($Root, $asset.Dir)
    [System.IO.Directory]::CreateDirectory($dir) | Out-Null
    $label = "$($asset.Dir)\$($asset.Name)"

    try {
        if ($asset.Kind -eq 'zip') {
            $marker = [System.IO.Path]::Combine($dir, ".runtime-verified.$($asset.MarkerId).sha256")
            if ([System.IO.File]::Exists($marker) -and ((Read-Text $marker) -ceq $asset.Sha)) {
                Write-Host "[skip] $label (runtime already verified)"
                $skipped++
                continue
            }

            $zip = [System.IO.Path]::Combine($WorkDir, $asset.Name)
            Write-Host "[get ] $label"
            Invoke-Download -Url $asset.Url -Destination $zip
            $actual = Get-FileSha256 $zip
            if ($actual -ne $asset.Sha) {
                throw "SHA256 mismatch for $($asset.Name): expected $($asset.Sha), got $actual"
            }

            Write-Host "[unzip] $label -> $($asset.Dir)"
            Expand-Zip -ZipPath $zip -Destination $dir -FilterLlamaRuntime:($asset.Dir -ieq 'runtime\llama')
            Write-Text -Path $marker -Value $asset.Sha
            [System.IO.File]::Delete($zip)
            $done++
            continue
        }

        $target = [System.IO.Path]::Combine($dir, $asset.Name)
        $verifiedMarker = "$target.verified.sha256"
        if ([System.IO.File]::Exists($target) -and [System.IO.File]::Exists($verifiedMarker)) {
            $info = New-Object System.IO.FileInfo $target
            $expectedStamp = "$($asset.Sha)|$($info.Length)|$($info.LastWriteTimeUtc.Ticks)"
            if ((Read-Text $verifiedMarker) -ceq $expectedStamp) {
                Write-Host "[skip] $label (already verified)"
                $skipped++
                continue
            }
        }

        $part = "$target.download"
        Write-Host "[get ] $label"
        Invoke-Download -Url $asset.Url -Destination $part
        $actual = Get-FileSha256 $part
        if ($actual -ne $asset.Sha) {
            throw "SHA256 mismatch for $($asset.Name): expected $($asset.Sha), got $actual"
        }

        Copy-ToTarget -Source $part -Target $target
        $installed = New-Object System.IO.FileInfo $target
        Write-Text -Path $verifiedMarker -Value "$($asset.Sha)|$($installed.Length)|$($installed.LastWriteTimeUtc.Ticks)"
        $done++
    }
    catch {
        Write-Warning "[FAIL] $label : $($_.Exception.Message)"
        $failed += $label
    }
}

Write-Host ''
Write-Host "Done: $done downloaded, $skipped up-to-date, $($failed.Count) failed."
if ($failed.Count -gt 0) {
    $failed | ForEach-Object { Write-Host "  failed: $_" }
    Write-Host 'Re-run this script, or download the assets from the in-app Settings page.'
    exit 1
}
exit 0
