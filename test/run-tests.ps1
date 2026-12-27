$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'dist\LanBeam.exe'
if (-not (Test-Path $exe)) { throw "LanBeam.exe not found at $exe" }

$work = Join-Path $env:TEMP ('LanBeamTest_' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$pc1Cfg = Join-Path $work 'pc1_cfg'
$pc2Cfg = Join-Path $work 'pc2_cfg'
$pc1Save = Join-Path $work 'pc1_save'
$pc2Save = Join-Path $work 'pc2_save'
$srcDir = Join-Path $work 'src_files'
New-Item -ItemType Directory -Path $pc1Cfg, $pc2Cfg, $pc1Save, $pc2Save, $srcDir -Force | Out-Null

$p1 = $null
$p2 = $null

function Get-Token($baseUrl) {
  $html = (Invoke-WebRequest -UseBasicParsing -Uri "$baseUrl/").Content
  if ($html -match 'window\.__LANBEAM_TOKEN__\s*=\s*"([a-f0-9]+)"') {
    return $Matches[1]
  }
  throw "Could not extract session token from $baseUrl"
}

function Api-Post($baseUrl, $token, $path, $obj) {
  $json = $obj | ConvertTo-Json -Depth 6 -Compress
  $resp = Invoke-WebRequest -UseBasicParsing -Method POST -Uri "$baseUrl$path" `
    -Headers @{ 'X-LanBeam-Token' = $token; 'Content-Type' = 'application/json; charset=utf-8' } `
    -Body $json
  return ($resp.Content | ConvertFrom-Json)
}

function Api-Get($baseUrl, $path) {
  $resp = Invoke-WebRequest -UseBasicParsing -Uri "$baseUrl$path"
  return ($resp.Content | ConvertFrom-Json)
}

try {
  Write-Output "Starting 2 headless LanBeam.exe peers..."
  $p1Err = Join-Path $work 'p1.err'
  $p2Err = Join-Path $work 'p2.err'
  $p1 = Start-Process -FilePath $exe -ArgumentList @(
    '--headless', '--port', '38720', '--discovery-port', '38721', '--data-port', '38722',
    '--name', 'Test-PC-One', '--config-dir', $pc1Cfg, '--save-dir', $pc1Save
  ) -PassThru -WindowStyle Hidden -RedirectStandardError $p1Err

  $p2 = Start-Process -FilePath $exe -ArgumentList @(
    '--headless', '--port', '38820', '--discovery-port', '38821', '--data-port', '38822',
    '--name', 'Test-PC-Two', '--config-dir', $pc2Cfg, '--save-dir', $pc2Save
  ) -PassThru -WindowStyle Hidden -RedirectStandardError $p2Err

  $u1 = 'http://127.0.0.1:38720'
  $u2 = 'http://127.0.0.1:38820'

  # Wait for HTTP endpoints
  $ready = $false
  for ($i = 0; $i -lt 30; $i++) {
    if ($p1.HasExited -or $p2.HasExited) {
      $e1 = if (Test-Path $p1Err) { Get-Content $p1Err -Raw } else { '' }
      $e2 = if (Test-Path $p2Err) { Get-Content $p2Err -Raw } else { '' }
      throw "A peer exited early (p1=$($p1.HasExited):$e1 p2=$($p2.HasExited):$e2)"
    }
    try {
      $null = Invoke-WebRequest -UseBasicParsing -Uri "$u1/peer/info" -TimeoutSec 2
      $null = Invoke-WebRequest -UseBasicParsing -Uri "$u2/peer/info" -TimeoutSec 2
      $ready = $true
      break
    } catch {
      Start-Sleep -Milliseconds 200
    }
  }
  if (-not $ready) { throw "Instances did not become ready in time." }

  $tok1 = Get-Token $u1
  $tok2 = Get-Token $u2
  Write-Output "[PASS] Embedded UI + session token verified"

  # 1. Verify UI assets & exe download
  $css = Invoke-WebRequest -UseBasicParsing -Uri "$u1/styles.css"
  $js  = Invoke-WebRequest -UseBasicParsing -Uri "$u1/app.js"
  $dl  = Invoke-WebRequest -UseBasicParsing -Uri "$u1/download/LanBeam.exe"
  if ($css.StatusCode -ne 200 -or $js.StatusCode -ne 200 -or $dl.RawContentLength -lt 50000) {
    throw "Static UI or exe download failed"
  }
  Write-Output "[PASS] Static UI assets and LanBeam.exe self-download verified"

  # 2. Verify token security on POST /api/settings
  $forbidden = $false
  try {
    $null = Invoke-WebRequest -UseBasicParsing -Method POST -Uri "$u1/api/settings" -Body '{"deviceName":"Hacked"}'
  } catch {
    if ($_.Exception.Response -and ([int]$_.Exception.Response.StatusCode -eq 403)) { $forbidden = $true }
  }
  if (-not $forbidden) { throw "Expected 403 when missing X-LanBeam-Token" }
  Write-Output "[PASS] Local API token protection verified (403 without token)"

  # 3. Connect PC1 -> PC2 by IP
  $conn = Api-Post $u1 $tok1 '/api/peer/connect' @{ ip = '127.0.0.1'; port = 38820 }
  $peer2Id = $conn.peer.Id
  if (-not $peer2Id -or $conn.peer.Name -ne 'Test-PC-Two') { throw "Peer connect failed" }
  Write-Output "[PASS] Peer connection PC1 -> PC2 verified ($peer2Id)"

  # 4. Direct Chat PC1 -> PC2
  $null = Api-Post $u1 $tok1 '/api/chat/send' @{ peerId = $peer2Id; channel = 'direct'; text = 'Hello Gigabit LAN!' }
  Start-Sleep -Milliseconds 200
  $s2 = Api-Get $u2 '/api/state'
  $foundMsg = $s2.messages | Where-Object { $_.Text -eq 'Hello Gigabit LAN!' }
  if (-not $foundMsg) { throw "Chat message not received by PC2" }
  Write-Output "[PASS] Real-time direct chat verified"

  # 5. Interactive Accept + 128 MB Multi-Stream Transfer + SHA-256 verification
  $null = Api-Post $u1 $tok1 '/api/settings' @{ parallelStreams = 4; verifySha256 = $true }
  $null = Api-Post $u2 $tok2 '/api/settings' @{ parallelStreams = 4; verifySha256 = $true; autoAccept = $false }

  $bigFile = Join-Path $srcDir 'speedtest_128mb.bin'
  $fs = [System.IO.File]::Create($bigFile)
  $rng = New-Object System.Random(42)
  $block = New-Object byte[] (4 * 1024 * 1024)
  $rng.NextBytes($block)
  for ($k = 0; $k -lt 32; $k++) { $fs.Write($block, 0, $block.Length) }
  $fs.Close()
  $srcHash = (Get-FileHash -Path $bigFile -Algorithm SHA256).Hash

  $sendRes = Api-Post $u1 $tok1 '/api/send' @{ peerId = $peer2Id; paths = @($bigFile) }
  $jobId = $sendRes.job.Id

  # Wait for pending_accept on PC2 then accept
  $accepted = $false
  for ($i = 0; $i -lt 30; $i++) {
    $st2 = Api-Get $u2 '/api/state'
    $inc = $st2.transfers | Where-Object { $_.Id -eq $jobId }
    if ($inc -and $inc.Status -eq 'pending_accept') {
      $null = Api-Post $u2 $tok2 '/api/transfer/accept' @{ transferId = $jobId }
      $accepted = $true
      break
    }
    Start-Sleep -Milliseconds 100
  }
  if (-not $accepted) { throw "PC2 did not see pending_accept offer" }

  # Wait for completion on both PCs
  $doneJob = $null
  for ($i = 0; $i -lt 120; $i++) {
    $st1 = Api-Get $u1 '/api/state'
    $j1 = $st1.transfers | Where-Object { $_.Id -eq $jobId }
    if ($j1 -and ($j1.Status -eq 'completed' -or $j1.Status -eq 'failed')) {
      $doneJob = $j1
      break
    }
    Start-Sleep -Milliseconds 200
  }
  if (-not $doneJob -or $doneJob.Status -ne 'completed') {
    throw "128 MB transfer did not complete: $($doneJob.Status) $($doneJob.Error)"
  }

  $recvFile = Join-Path $pc2Save 'speedtest_128mb.bin'
  if (-not (Test-Path $recvFile)) { throw "Received file missing at $recvFile" }
  $dstHash = (Get-FileHash -Path $recvFile -Algorithm SHA256).Hash
  if ($srcHash -ne $dstHash) { throw "SHA-256 mismatch! src=$srcHash dst=$dstHash" }
  Write-Output "[PASS] 128 MB 4-stream transfer + SHA-256 verified! Avg=$($doneJob.AverageMbps) Mbps, Peak=$($doneJob.PeakMbps) Mbps"

  # 6. Auto-accept Nested Folder Transfer (including empty 0-byte file)
  $null = Api-Post $u2 $tok2 '/api/settings' @{ autoAccept = $true; verifySha256 = $false }
  $folder = Join-Path $srcDir 'ProjectBundle'
  $sub = Join-Path $folder 'nested\deep'
  New-Item -ItemType Directory -Path $sub -Force | Out-Null
  [System.IO.File]::WriteAllText((Join-Path $folder 'readme.txt'), 'LanBeam folder root')
  [System.IO.File]::WriteAllText((Join-Path $sub 'config.json'), '{"speed":"1gbps"}')
  [System.IO.File]::WriteAllBytes((Join-Path $sub 'empty.dat'), [byte[]]@())

  $fRes = Api-Post $u1 $tok1 '/api/send' @{ peerId = $peer2Id; paths = @($folder) }
  $fJobId = $fRes.job.Id
  $fDone = $null
  for ($i = 0; $i -lt 60; $i++) {
    $st1 = Api-Get $u1 '/api/state'
    $j1 = $st1.transfers | Where-Object { $_.Id -eq $fJobId }
    if ($j1 -and ($j1.Status -eq 'completed' -or $j1.Status -eq 'failed')) {
      $fDone = $j1
      break
    }
    Start-Sleep -Milliseconds 100
  }
  if (-not $fDone -or $fDone.Status -ne 'completed') { throw "Folder transfer failed: $($fDone.Status)" }
  Start-Sleep -Milliseconds 200

  $expectedReadme = Join-Path $pc2Save 'ProjectBundle\readme.txt'
  if (-not (Test-Path $expectedReadme)) {
    $st2dbg = Api-Get $u2 '/api/state'
    $filesDbg = (Get-ChildItem -Path $pc2Save -Recurse -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName) -join '; '
    $t1Json = $fDone | ConvertTo-Json -Depth 5 -Compress
    $t2Json = ($st2dbg.transfers | Where-Object { $_.Id -eq $fJobId }) | ConvertTo-Json -Depth 5 -Compress
    throw "Missing $expectedReadme | files=[$filesDbg] | t1=$t1Json | t2=$t2Json"
  }
  $r1 = [System.IO.File]::ReadAllText($expectedReadme)
  $r2 = [System.IO.File]::ReadAllText((Join-Path $pc2Save 'ProjectBundle\nested\deep\config.json'))
  $r3 = (Get-Item (Join-Path $pc2Save 'ProjectBundle\nested\deep\empty.dat')).Length
  if ($r1 -ne 'LanBeam folder root' -or $r2 -ne '{"speed":"1gbps"}' -or $r3 -ne 0) {
    throw "Folder contents mismatch"
  }
  Write-Output "[PASS] Nested folder transfer (including 0-byte file) verified"

  # 7. Web Guest Upload & Chat
  $guestPayload = [System.Text.Encoding]::UTF8.GetBytes("Guest uploaded text content")
  $gUp = Invoke-WebRequest -UseBasicParsing -Method POST -Uri "$u2/guest/upload?filename=guest_note.txt" -Body $guestPayload
  $gChat = Invoke-WebRequest -UseBasicParsing -Method POST -Uri "$u2/guest/chat" -ContentType 'application/json' -Body '{"name":"Phone","text":"Hi from browser"}'
  if (-not (Test-Path (Join-Path $pc2Save 'guest_note.txt'))) { throw "Guest upload missing" }
  Write-Output "[PASS] Web Guest upload & chat verified"

  # 8. Diagnostics & Bidirectional /peer/hello
  $diag = Api-Get $u1 '/api/diagnostics'
  if (-not $diag.ok) { throw "Diagnostics endpoint failed" }
  $s2AfterHello = Api-Get $u2 '/api/state'
  $pc1OnPc2 = $s2AfterHello.peers | Where-Object { $_.Name -eq 'Test-PC-One' -and $_.Online -eq $true }
  if (-not $pc1OnPc2) { throw "Bidirectional /peer/hello did not register Test-PC-One on Test-PC-Two" }
  Write-Output "[PASS] Diagnostics & bidirectional /peer/hello verified"

  Write-Output "ALL TESTS PASSED!"
}
finally {
  if ($p1 -and -not $p1.HasExited) { Stop-Process -Id $p1.Id -Force -ErrorAction SilentlyContinue }
  if ($p2 -and -not $p2.HasExited) { Stop-Process -Id $p2.Id -Force -ErrorAction SilentlyContinue }
  Start-Sleep -Milliseconds 200
  if (Test-Path $work) { Remove-Item -Path $work -Recurse -Force -ErrorAction SilentlyContinue }
}
