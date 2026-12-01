# 拾字寶 3wa_shizibao

Windows x64 的本機 OCR 微服務。PP-OCRv6 Tiny、ONNX Runtime CPU，不需要 Python、GPU 或另裝 .NET Runtime。啟動時先載入模型並用內建影像預跑偵測和辨識，預跑完成才開始監聽。模型留在記憶體供後續請求重用；更換模型檔後需重啟。

## 試用

1. 執行 `artifacts\win-x64\shizibao.exe`。首次啟動會解壓內嵌的原生函式庫到使用者暫存區。
2. 開啟 [http://localhost:17400](http://localhost:17400)。拖放或選圖，按 **開始辨識**。用 AJAX/Fetch 傳圖，不重新載入整頁。
3. 左側畫每行文字的四點框，右側顯示文字及 JSON。可切換成 Base64 上傳，或手動貼純 Base64／Data URL。
4. 命令列前景執行用 Ctrl+C 停止。不會自動註冊服務或 Windows 排程。

`index.html` 是測試頁原始檔，已嵌入 EXE；修改頁面需重新建置，請由服務網址開啟，不要直接用 file:// 開。服務只綁 IPv4／IPv6 loopback；外部網頁的跨來源請求不開放。

## API

同一個 `POST /ocr` 支援：

- multipart/form-data：一個檔案欄位，名為 `image`。
- application/json：`{"image_base64":"..."}`，純 Base64 或 `data:image/...;base64,...`。
- image/png、image/jpeg、image/webp 或 application/octet-stream：原始圖檔 bytes。

PowerShell：

```powershell
curl.exe -F "image=@sample.png" http://localhost:17400/ocr

$b64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes("$PWD\sample.png"))
Invoke-RestMethod http://localhost:17400/ocr -Method Post -ContentType 'application/json' -Body (@{image_base64=$b64} | ConvertTo-Json -Compress)
```

回傳 `ok`、`width`、`height`、`text`、`lines`、`elapsed_ms`。每行包含 `text`、辨識分數 `score` 與 `polygon`（四個 `{x,y}`，原始解碼像素，左上為原點；不套用 EXIF 旋轉）。無文字回傳空陣列。上限為每張 10 MiB、每邊 8192 px、合計 20 MP；繁忙時回 429。圖片不落盤。第一版以一般正向文件與截圖為主，不做整頁方向判定、表格語義或手寫品質保證。

`GET /health` 在預跑完成之後回報 CPU 與模型名稱。

## 建置與驗證

在 Windows x64、.NET SDK 10.0.401 環境執行 `build.bat`。建置時從 NuGet 與 RapidOCR 的固定版本來源取得依賴，使用套件鎖與 SHA-256 驗證模型；部署後無需下載。要搬移時，把 `shizibao.exe` 與 `models` 目錄一併複製。v5 方向分類 ONNX 是目前函式庫初始化需要的檔案，執行時停用方向分類。

啟動後執行 `powershell -NoProfile -File .\smoke.ps1`。測試使用固定的合成繁中／英文文件圖，驗證圖檔、Base64、Data URL、座標與錯誤回應，不修改系統設定。

模型與依賴：[PaddleOCR](https://github.com/PaddlePaddle/PaddleOCR) · [RapidOCR 模型來源](https://github.com/RapidAI/RapidOCR/blob/main/python/rapidocr/default_models.yaml) · [RapidOcrNet](https://github.com/BobLd/RapidOcrNet) · [ONNX Runtime](https://github.com/microsoft/onnxruntime) · [SkiaSharp](https://github.com/mono/SkiaSharp)。

GitHub [Actions](https://github.com/shadowjohn/3wa_shizibao/actions/workflows/windows.yml) 會建置與實測 Windows x64 版。main 或手動執行成功後，可在該次執行的 Artifacts 下載含版號的 EXE＋模型，保留 30 天。PR 只建置及測試，不上傳成品。
