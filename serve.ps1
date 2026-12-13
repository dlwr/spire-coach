Set-Location $PSScriptRoot
$w = "$HOME/ghq/github.com/hmty-CHEN/AlphaDefect-Public/weights"
$engine = "$HOME/.local/share/sls2/engine-v0.115.0/engine/Sts2Headless/bin/Release/net9.0/Sts2Headless.dll"
New-Item -ItemType Directory -Force out | Out-Null
$env:PATH = "$HOME\AppData\Local\Packages\Claude_pzs8sxrjxfjjc\LocalCache\Local\mise\installs\dotnet\9.0.321;$env:PATH"
cmd /c ".venv\Scripts\python.exe -I probe\serve.py --engine `"$engine`" --ckpt `"$w/files_v6/ironclad_ema_v24782.pt`" --ckpt `"DEFECT=$w/files/student_e_v165018.pt`" --ckpt `"$w/files_v4/silent_ema_v26428.pt`" --ckpt `"$w/files_v2/regent_student_e8.pt`" --ckpt `"$w/files_v5/fool_ema_v24181.pt`" --ckpt `"$w/files_v6/necrobinder_raw_v25875.pt`" >> out\serve.log 2>&1"
