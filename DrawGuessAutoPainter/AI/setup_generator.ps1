$ErrorActionPreference = "Stop"
$root = Join-Path $env:LOCALAPPDATA "DrawGuessAutoPainter"
$pythonDir = Join-Path $root "Python311"
$python = Join-Path $pythonDir "python.exe"
$log = Join-Path $root "install.log"
New-Item -ItemType Directory -Force -Path $root | Out-Null
Start-Transcript -Path $log -Append | Out-Null

function Invoke-DownloadWithRetry {
    param([string]$Url, [string]$Destination, [string]$Name)
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        try {
            Write-Output "$Name（第 $attempt/4 次尝试）..."
            Invoke-WebRequest -Uri $Url -OutFile $Destination -UseBasicParsing -TimeoutSec 180
            if (-not (Test-Path $Destination) -or (Get-Item $Destination).Length -lt 1MB) {
                throw "下载文件不存在或大小异常。"
            }
            return
        }
        catch {
            Write-Output "$Name 失败：$($_.Exception.Message)"
            if ($attempt -eq 4) { throw }
            Start-Sleep -Seconds (5 * $attempt)
        }
    }
}

function Invoke-PipWithRetry {
    param([string[]]$PipArgs, [string]$Name)
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        Write-Output "$Name（第 $attempt/3 次尝试）..."
        & $python @PipArgs 2>&1 | ForEach-Object { Write-Output $_ }
        if ($LASTEXITCODE -eq 0) { return }
        Write-Output "$Name 失败，pip 退出代码：$LASTEXITCODE"
        if ($attempt -eq 3) { throw "$Name 连续失败，pip 退出代码：$LASTEXITCODE。详细信息见 $log" }
        Start-Sleep -Seconds (8 * $attempt)
    }
}

try {
    if (-not (Test-Path $python)) {
        $installer = Join-Path $env:TEMP "python-3.11.9-amd64.exe"
        $url = "https://www.python.org/ftp/python/3.11.9/python-3.11.9-amd64.exe"
        Invoke-DownloadWithRetry -Url $url -Destination $installer -Name "下载 Python 3.11"
        Write-Output "正在安装本地 Python..."
        $installerArgs = @("/quiet", "InstallAllUsers=0", "Include_launcher=0", "Include_pip=1", "Include_test=0", "PrependPath=0", "Shortcuts=0", ("TargetDir=" + [char]34 + $pythonDir + [char]34))
        $p = Start-Process -FilePath $installer -ArgumentList $installerArgs -Wait -PassThru
        if ($p.ExitCode -ne 0) { throw "Python 安装失败，退出代码：$($p.ExitCode)" }
    }
    if (-not (Test-Path $python)) { throw "没有找到 Python：$python" }

    Invoke-PipWithRetry -PipArgs @("-m", "pip", "install", "--upgrade", "pip", "--retries", "5", "--timeout", "60") -Name "更新 pip"
    Invoke-PipWithRetry -PipArgs @("-m", "pip", "install", "torch==2.6.0", "torchvision==0.21.0", "--index-url", "https://pypi.org/simple", "--extra-index-url", "https://download.pytorch.org/whl/cu124", "--retries", "5", "--timeout", "60") -Name "安装 CUDA 版 PyTorch"
    Invoke-PipWithRetry -PipArgs @("-m", "pip", "install", "diffusers==0.32.2", "transformers==4.48.3", "accelerate==1.3.0", "huggingface_hub==0.28.1", "safetensors==0.5.2", "sentencepiece==0.2.0", "protobuf==5.29.3", "--retries", "5", "--timeout", "60") -Name "安装 Stable Diffusion 文生图组件"

    Set-Content -Path (Join-Path $root "generator.ready") -Value "Taiyi generator environment ready" -Encoding UTF8
    Write-Output "本地文生图运行环境安装完成。首次生成时还会下载约 5.4GB 的模型文件。"
}
catch {
    Write-Output "安装失败详情：$($_.Exception.ToString())"
    throw
}
finally {
    Stop-Transcript | Out-Null
}
