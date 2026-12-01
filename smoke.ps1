param([string]$BaseUrl='http://localhost:17400')
$ErrorActionPreference='Stop'
function Assert($yes,[string]$message){ if(!$yes){throw $message} }
Add-Type -AssemblyName System.Drawing
$img=Join-Path ([IO.Path]::GetTempPath()) ("shizibao-doc-$([guid]::NewGuid()).png")
$bmp=[Drawing.Bitmap]::new(960,420)
$g=[Drawing.Graphics]::FromImage($bmp)
$font=[Drawing.Font]::new('Microsoft JhengHei',38,[Drawing.FontStyle]::Bold,[Drawing.GraphicsUnit]::Pixel)
try {
  $g.Clear([Drawing.Color]::White)
  $g.TextRenderingHint=[Drawing.Text.TextRenderingHint]::AntiAliasGridFit
  $zh=-join (0x81fa,0x4e2d,0x5de5,0x4f5c,0x65e5,0x8a8c | ForEach-Object {[char]$_})
  $g.DrawString($zh,$font,[Drawing.Brushes]::Black,60,75)
  $g.DrawString('Local OCR test 2026',$font,[Drawing.Brushes]::Black,60,215)
  $bmp.Save($img,[Drawing.Imaging.ImageFormat]::Png)
} finally { $font.Dispose(); $g.Dispose(); $bmp.Dispose() }
try {
  $page=Invoke-WebRequest "$BaseUrl/index.html"
  Assert ($page.StatusCode -eq 200 -and $page.Content.Contains("fetch('/ocr'")) 'AJAX test page missing'
  $blocked=curl.exe -sS -o NUL -w '%{http_code}' -H 'Origin: https://example.invalid' "$BaseUrl/health"
  Assert ($blocked -eq '403') 'Cross-origin request must be blocked'
  $health=Invoke-RestMethod "$BaseUrl/health"
  Assert ($health.provider -eq 'CPU' -and $health.model -eq 'PP-OCRv6 Tiny') 'Unexpected health response'
  $a=curl.exe -fsS -F "image=@$img;type=image/png" "$BaseUrl/ocr" | ConvertFrom-Json
  if($LASTEXITCODE){throw 'multipart failed'}
  $b64=[Convert]::ToBase64String([IO.File]::ReadAllBytes($img))
  $b=Invoke-RestMethod "$BaseUrl/ocr" -Method Post -ContentType 'application/json' -Body (@{image_base64=$b64}|ConvertTo-Json -Compress)
  $c=Invoke-RestMethod "$BaseUrl/ocr" -Method Post -ContentType 'application/json' -Body (@{image_base64="data:image/png;base64,$b64"}|ConvertTo-Json -Compress)
  Assert ($a.width -eq 960 -and $a.height -eq 420 -and $a.lines.Count -ge 2) 'Missing document lines or dimensions'
  Assert ($a.text -match 'Local OCR test 2026') 'English recognition failed'
  Write-Host ('Expected line: ' + $zh + '; actual: ' + $a.lines[0].text)
  Assert ($a.text.Contains($zh)) 'Traditional Chinese recognition failed'
  Assert ($a.text -ceq $b.text -and $a.text -ceq $c.text) 'Text differs by input type'
  $ref=$a.lines|ConvertTo-Json -Depth 8 -Compress
  Assert ($ref -ceq ($b.lines|ConvertTo-Json -Depth 8 -Compress) -and $ref -ceq ($c.lines|ConvertTo-Json -Depth 8 -Compress)) 'Polygons differ by input type'
  foreach($l in $a.lines){
    Assert ($l.polygon.Count -eq 4) 'Missing polygon corners'
    foreach($pt in $l.polygon){Assert ($pt.x -ge 0 -and $pt.x -lt 960 -and $pt.y -ge 0 -and $pt.y -lt 420) 'Point outside input'}
  }
  $status=curl.exe -sS -o NUL -w '%{http_code}' -H 'Content-Type: application/json' -d '{"image_base64":"!"}' "$BaseUrl/ocr"
  Assert ($status -eq '400') 'Invalid Base64 must return 400'
  $status=curl.exe -sS -o NUL -w '%{http_code}' -H 'Content-Type: image/png' --data-binary 'not an image' "$BaseUrl/ocr"
  Assert ($status -eq '400') 'Invalid image must return 400'
  [pscustomobject]@{ok=$true;text=$a.text;multipart_ms=$a.elapsed_ms;base64_ms=$b.elapsed_ms;data_url_ms=$c.elapsed_ms;lines=$a.lines} | ConvertTo-Json -Depth 8
} finally { Remove-Item -LiteralPath $img -ErrorAction SilentlyContinue }
