$ErrorActionPreference = "Stop"
$root = Join-Path $env:LOCALAPPDATA "DrawGuessAutoPainter"
$pythonDir = Join-Path $root "Python311"
$python = Join-Path $pythonDir "python.exe"
New-Item -ItemType Directory -Force -Path $root | Out-Null

if (-not (Test-Path $python)) {
    $installer = Join-Path $env:TEMP "python-3.11.9-amd64.exe"
    $url = "https://www.python.org/ftp/python/3.11.9/python-3.11.9-amd64.exe"
    Write-Output "正在下载 Python 3.11 运行环境..."
    Invoke-WebRequest -Uri $url -OutFile $installer
    Write-Output "正在安装本地 Python..."
    $installerArgs = @("/quiet", "InstallAllUsers=0", "Include_launcher=0", "Include_pip=1", "Include_test=0", "PrependPath=0", "Shortcuts=0", "TargetDir=`"$pythonDir`"")
    $p = Start-Process -FilePath $installer -ArgumentList $installerArgs -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "Python 安装失败，退出代码：$($p.ExitCode)" }
}
if (-not (Test-Path $python)) { throw "没有找到 Python：$python" }

Write-Output "正在安装 NVIDIA CUDA 版 PyTorch（安装包较大，请保持网络连接）..."
& $python -m pip install --upgrade pip
if ($LASTEXITCODE -ne 0) { throw "pip 更新失败" }

& $python -m pip install torch==2.6.0 torchvision==0.21.0 --index-url https://pypi.org/simple --extra-index-url https://download.pytorch.org/whl/cu124
if ($LASTEXITCODE -ne 0) { throw "CUDA 版 PyTorch 安装失败" }

Write-Output "正在安装 Stable Diffusion 文生图组件..."
& $python -m pip install diffusers==0.32.2 transformers==4.48.3 accelerate==1.3.0 huggingface_hub==0.28.1 safetensors==0.5.2 sentencepiece==0.2.0 protobuf==5.29.3
if ($LASTEXITCODE -ne 0) { throw "文生图组件安装失败" }

Set-Content -Path (Join-Path $root "generator.ready") -Value "Taiyi generator environment ready" -Encoding UTF8
Write-Output "本地文生图运行环境安装完成。首次生成时还会下载约 5.4GB 的模型文件。"
