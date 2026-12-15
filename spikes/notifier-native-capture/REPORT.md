# BIGIS #8 — Spike Report & Design: iPop Notifier Native Capture

- **Branch:** `feat/notifier-native-capture` (base `main` commit `7555609`, tanpa menyentuh `hotfix/notifier-remote-182`)
- **Status:** SPIKE + DESAIN selesai, belum di-wire ke UI `src/IPop.Notifier/` (menunggu persetujuan owner)

---

## 1. Ringkasan Eksekutif

Prototipe terisolasi di `spikes/notifier-native-capture/` membuktikan bahwa pipeline **Windows.Graphics.Capture (WGC) -> Direct3D11 GPU Color Conversion (`ID3D11VideoProcessor` BGRA8->NV12) -> Media Foundation `IMFSinkWriter` Hardware H.264 (`Intel Quick Sync Video` zero-copy D3D11) -> `Livekit.Rtc.Dotnet` (`EncodedVideoSource` / `EncoderBackendPreEncoded`)** mampu mem-publish **59,5–60,0 fps stabil ke LiveKit SFU** dengan **CPU publisher 1,03–1,70%** dan **total waktu frame pipeline ~0,54–0,94 ms**.

Temuan krusial dari pengujian langsung:
1. **`Livekit.Rtc.Dotnet` raw `VideoSource` memakai CPU `OpenH264` di Windows, BUKAN hardware encoder** (`impl='OpenH264'`, CPU `5,92%`, pipeline `3,98 ms/frame`, memaksa readback GPU->CPU). Jalur **`EncodedVideoSource` + `EncoderBackendPreEncoded`** mutlak diperlukan untuk bypass `OpenH264` sehingga encode tetap zero-copy di GPU (`impl='LiveKit pre-encoded passthrough'`, CPU `1,06%` — ~5,6x lebih hemat CPU).
2. **`IMFTransform` async langsung ke Intel Quick Sync MFT gagal pada `ProcessOutput`** (`0x8000FFFF` / `MFT_OUTPUT_DATA_BUFFER_NO_SAMPLE`), sedangkan **`IMFSinkWriter` + custom COM `IMFMediaSink`/`IMFStreamSink`** (`SinkWriterH264Encoder.cs`) berjalan mulus di hardware GPU yang sama (`hw=True`, encode `0,67–0,94 ms/frame`).
3. **Keterbatasan lingkungan test saat ini:** Sesi host adalah Windows RDP (`1872x953`, 1 monitor virtual, WGC unique update cap RDP ~32 fps; pipeline mem-pace frame duplikat ke 60 fps). Staging LiveKit (`ws://staging.192.168.2.89.nip.io/rtc`) menolak akses tanpa JWT secret staging (secret tidak tersedia di repo), sehingga benchmark end-to-end dijalankan ke `livekit/livekit-server:v1.13.11 --dev` lokal via Docker. Uji fisik 2-monitor console (`2560x1440` + `1920x1080` 180Hz) & switch `Mon1<->Mon2` belum bisa dijalankan di sesi RDP dan wajib diverifikasi pada console fisik saat fase pilot.

---

## 2. Hasil Benchmark vs Baseline 1.8.1 / 1.8.2

Sumber baseline 1.8.1 & 1.8.2: `C:/ipop-ops/notifier/bug-reports/2026-11-27-remote-stream/NATIVE-CAPTURE-OPTIONS.md`.

| Skenario | FPS Publish / Outbound | FPS Subscriber | Latensi Frame / Switch | CPU Publisher (14 core) | RAM (Working Set) | Keterangan |
|---|---:|---:|---|---:|---:|---|
| **1.8.1 WebView2** (Auto/Smooth/Sharp) | 29–30 / 47–52 / 27–29 | ~30–50 | — | Lebih tinggi (OpenH264 SW) | +80–120 MB WebView2 | Limit WebView2 `getDisplayMedia` |
| **1.8.2 WebView2 tuned** (`D3D12VEA`) | ~47–49 (Auto/Smooth), ~29 (1440p Sharp) | ~47–49 | Switch Mon1↔2: start 0,7–3s, first frame 2–4s | WebView2 + Chromium GPU | +80–120 MB extra env | Ceiling ~48–50 fps, tanpa opsi `"All"` |
| **Spike #1: WGC + MF HW H264** (`1080p60`, cursor ON) | **59,5 / 59,0 fps** | **62,0 fps** (`dropped=0`, sep. process) | First frame **11–16 ms**, Pipe `0,54 ms`, Enc `0,67 ms`, RTT `1,08 ms` | **1,06%** | 236,5 MB *(dev runtime)* | `impl='LiveKit pre-encoded passthrough'` |
| **Spike #2: WGC + MF HW H264** (`1872x952@60` native) | **59,5 / 60,0 fps** | — | First frame **31 ms**, Pipe `0,66 ms`, Enc `0,84 ms` | **1,03%** | 265,5 MB | Zero-copy GPU scale + NV12 |
| **Spike #3: WGC + `livekit_ffi` raw `VideoSource`** (`1080p60`) | 60,0 / 61,0 fps | — | First frame `26 ms`, Pipe `3,98 ms` | **5,92%** | 259,7 MB | **`OpenH264` SW + CPU readback** (~5,6x CPU #1) |
| **Spike #4: DXGI Desktop Dup + MF HW H264** (`1080p60`) | **59,2 / 60,0 fps** | — | First frame **0 ms** (idle), Pipe `0,79 ms`, Enc `0,83 ms` | **1,70%** | 252,0 MB | Gagal di cross-GPU / hybrid laptop tanpa fallback |
| **Spike #5a: Synthetic `2560x1440@60`** + MF HW H264 | **59,5 / 60,0 fps** | — | Pipe `0,66 ms`, Enc `0,87 ms`, Bitrate `7,98 Mbps` | **1,48%** | 299,8 MB | `qualLim='LimitationNone'` |
| **Spike #5b: Simulated `"All"` 2-Monitor** (`4480x1440 -> 1920x616@60`) | **59,5 / 60,0 fps** | — | Pipe `0,69 ms`, Enc `0,94 ms`, Bitrate `7,42 Mbps` | **1,62%** | 284,1 MB | GPU `CopySubresourceRegion` + scale |

Verifikasi Kursor (`--verify-cursor`): `WGC IsCursorCaptureEnabled=true` terverifikasi menangkap kursor pada posisi lama & baru (`oldPos=252 px, newPos=252 px -> PASS`).

---

## 3. Rekomendasi Teknis, Lisensi, dan Dampak Ukuran Installer

### Pilihan Stack
1. **Capture:** **Windows.Graphics.Capture (`WGC`)** sebagai primary + **DXGI Desktop Duplication** opsional fallback jika nanti dibutuhkan.
   - **Alasan:** WGC aman di laptop hybrid iGPU+dGPU (DWM handles composition), per-monitor `CreateForMonitor` rapi, `IsCursorCaptureEnabled` akurat tanpa flicker XOR, `IsBorderRequired=false` (Win11 22000+), dan mudah membuat mode `"All"` dengan menggabungkan beberapa `WgcCapturer` ke satu tekstur virtual GPU (`WgcCapturer.StartAll`).
   - **Lisensi:** Built-in Windows Runtime / Win32 API (komponen OS Windows 10 19041+ / Windows 11) — **tanpa library pihak ketiga**.
2. **GPU Convert & Encode:** **`ID3D11VideoProcessor` (BGRA8 -> NV12) + Media Foundation `IMFSinkWriter` (Custom `IMFMediaSink`)** dengan HW preference & auto fallback MFT.
   - **Alasan:** Zero-copy di GPU memory, melewati bug async MFT Intel QSV pada `IMFTransform` langsung, dan konsisten untuk Intel QSV, NVIDIA NVENC, serta AMD AMF.
   - **Lisensi:** Built-in Windows Media Foundation / Direct3D11 COM interop — **tanpa library pihak ketiga**.
3. **Transport LiveKit:** **`Livekit.Rtc.Dotnet` (`v0.1.8`)** memakai **`EncodedVideoSource`** (`EncoderBackendPreEncoded`).
   - **Lisensi (verified di NuGet metadata/package):**
     - `Livekit.Rtc.Dotnet`: **Apache-2.0** (aman untuk penggunaan komersial & distribusi proprietary dengan menyertakan notice Apache-2.0; catat juga komponen `libwebrtc` di dalam `livekit_ffi.dll` berlisensi BSD-3-Clause).
     - `Google.Protobuf` (`3.36.2`, dependensi transitif): **BSD-3-Clause**.
   - **Data channels (`ctl`, `in`, `chat`, `clip`, `xfer`):** `Room.LocalParticipant.PublishDataAsync` / byte stream tersedia di `Livekit.Rtc.Dotnet`, atau **hybrid phase 1**: WebView2 host (`RemoteHost` UI minimal tanpa `getDisplayMedia`) tetap memegang kontrol/signaling/data channel sementara native publisher hanya mengambil alih track `screen_share` — atau migrasi penuh bertahap.

### Dampak Ukuran Installer (`win-x64`)
Diukur dari `dotnet publish CaptureSpike.csproj -c Release -r win-x64 --self-contained false`:

| Artefak Tambahan | Raw Size | Compressed (`.zip`, ~Velopack) |
|---|---:|---:|
| `livekit_ffi.dll` (`win-x64` native Rust+libwebrtc) | 24.371.712 B (**23,24 MB**) | 10.416.302 B (**9,93 MB**) |
| `LivekitRtc.dll` | 2.650.112 B (**2,53 MB**) | 1.250.591 B (**1,19 MB**) |
| `Google.Protobuf.dll` | 512.152 B (**0,49 MB**) | 199.225 B (**0,19 MB**) |
| **Total Dependensi LiveKit** | **27.533.976 B (26,26 MB)** | **11.866.118 B (11,32 MB)** |
| Interop Native Capture/Encode (`CaptureSpike.dll`) | 129.024 B (0,12 MB) | 54.924 B (0,05 MB) |

Catatan: Dari baseline installer Velopack `~35 MB` (`~70 MB` di disk), penambahan bersih paket installer adalah **`+11,32 MB` compressed (`+26,3 MB` di disk)** — masih ~45–47 MB total. WebView2 tidak bisa dihapus karena masih dipakai oleh tray UI & `Ui/remote-viewer.js`.

---

## 4. Analisis Risiko & Mitigasi

| Risiko | Dampak | Mitigasi yang Dirancang |
|---|---|---|
| **Driver GPU / Encoder HW gagal** (VM, RDP tanpa GPU HW, driver lama/corrupt, atau MFT menolak `SinkWriter`) | Stream black screen / gagal start | Pipeline deteksi `Hardware` vs `H264 Encoder MFT` software -> fallback otomatis ke WebView2 (`getDisplayMedia`) jika native pipeline gagal init atau 0 frame ter-encode dalam 2 detik pertama. |
| **Crash Native FFI (`livekit_ffi.dll` / driver GPU)** | Menjatuhkan proses utama `IPop.Notifier.exe` | **Isolasi Child Process (`IPop.Notifier.CaptureHost.exe` atau mode `--native-capture-worker`):** Notifier spawn worker terpisah; jika worker crash (access violation/driver TDR), Notifier menangkap exit code dan otomatis fallback ke WebView2 tanpa memutus session tray. |
| **UAC Prompt & Secure Desktop (Winlogon)** | WGC berjalan di desktop user biasa -> frame freeze/hitam saat UAC muncul atau lock screen | **Dua tahap:** Fase 1-2 (user-space capture) memberi notifikasi *"Paused on UAC/Secure Desktop"* memakai `DesktopState.cs` yang sudah ada. Fase 4 (opsional bila dibutuhkan IT admin) menambah helper Windows Service (`LocalSystem` dengan `CreateProcessAsUser` di Winlogon desktop + named pipe ke worker/LiveKit) terinspirasi arsitektur RustDesk/AnyDesk. |
| **RDP / Virtual Display & Dynamic DPI / Monitor Disconnect** | Resolusi ganjil (`1872x953`) bikin NV12 gagal, atau monitor dicabut saat share | Selalu bulatkan dimensi target ke kelipatan genap (`/ 2 * 2`, sudah dibuktikan di `Program.cs` skenario 2); tangani event `GraphicsCaptureItem.Closed` + `WM_DISPLAYCHANGE` untuk re-bind otomatis atau kembali ke Primary monitor. |
| **Codec Profile / SDP Collision (`level-asymmetry-allowed` / BUNDLE log)** | Viewer browser tertentu gagal decode jika Annex-B tidak kirim SPS/PPS berkala atau pakai High Profile yang tidak didukung | Paksa `Base` / `Constrained Baseline` atau `Main` Profile + **SPS/PPS disisipkan setiap IDR keyframe** (sudah diimplementasi via interval keyframe 2s di `SinkWriterH264Encoder`); uji interoperabilitas dengan `Ui/remote-viewer.js` Chromium/WebView2 viewer (dijadwalkan di Fase 1). |
| **Windows 10 versi < 1903 / border kuning WGC** | `CreateForMonitor` butuh Win10 1903+, `IsBorderRequired=false` butuh Win11 22000+ (atau AppCapability khusus di Win10 2004+) | `WgcCapturer` sudah membungkus `IsBorderRequired` dengan `try/catch`; cek `GraphicsCaptureSession.IsSupported()` saat startup -> fallback WebView2 di OS lama. |

---

## 5. Rencana Integrasi Bertahap (Feature Flag)

Semua integrasi dikendalikan oleh config/feature flag `Remote:CaptureMode` (`"auto"` | `"native"` | `"webview2"`, default awal `"webview2"` lalu `"native"` setelah pilot internal lulus) dan remote override dari API `/api/remote/...` jika diperlukan kill-switch cepat.

1. **Fase 0 — Validasi Console Fisik & Viewer Chromium (Pra-coding UI, 1-2 hari):**
   - Jalankan `CaptureSpike.exe` pada PC fisik 2 monitor (`2560x1440` + `1920x1080`, 180Hz) untuk mengukur switch time `Mon1 <-> Mon2` fisik dan real `"All"` multi-WGC.
   - Uji `CaptureSpike.exe --url <staging> --token <token>` menerbitkan ke room staging dan ditonton oleh **viewer WebView2/Chromium (`Ui/remote-viewer.js`)** untuk memverifikasi zero-issue decode Annex-B H.264 di browser.
2. **Fase 1 — Ekstraksi Worker Terisolasi + Feature Flag Fallback (Shadow / Canary):**
   - Pindahkan komponen teruji (`Monitors`, `D3D11Native`, `GpuColorConverter`, `WgcCapturer`, `SinkWriterH264Encoder`, `LiveKitSpikeClient`) menjadi modul kecil terisolasi (dapat dijalankan sebagai argumen `--capture-worker` pada `IPop.Notifier.exe` tanpa membuat `.exe` baru bila mau ringkas).
   - Feature flag `Remote:NativeCaptureEnabled` (default `false`, opt-in canary IT).
   - Saat aktif: WebView2 **hanya** render panel control host (`Ui/remote-host.js` tanpa extra `HostPage` capture WebView2 env — hemat 80–120 MB RAM), atau `RemoteHost` meneruskan token LiveKit ke native worker untuk mem-publish track `screen_share` sementara data channel `in`/`ctl`/`chat`/`clip`/`xfer` tetap di `RemoteHost` yang sudah stabil (zero regression untuk input injection & file transfer!).
   - Timeout 3 detik: jika native worker crash / gagal init HW -> otomatis fallback seamless ke alur WebView2 `getDisplayMedia`.
3. **Fase 2 — Fast Monitor Switching + Opsi `"All"`:**
   - Tambahkan command di data channel `ctl` untuk ganti target capture (`monitor:<idx>` atau `all`) tanpa disconnect room LiveKit: `WgcCapturer` swap item/recreate encoder pada resolusi baru dan kirim `ReplaceTrack` / re-publish mulus (<100 ms tanpa jeda 2–4 detik WebView2).
   - Tambahkan UI picker monitor + tombol `"All Monitors"` di `Ui/remote-host.js` / `Ui/remote-viewer.js`.
4. **Fase 3 — Dynamic Bitrate & Quality Preset (`Auto` / `Smooth` / `Sharp`):**
   - Gunakan `Livekit.Rtc.Dotnet` network stats / packet loss untuk adaptasi FPS (60/30) & bitrate (2–10 Mbps) dinamis, serta encoding `2560x1440@30` (Sharp) vs `1080p60` (Smooth).
5. **Fase 4 (Opsional) — Elevated Capture Service untuk UAC / Secure Desktop:**
   - Hanya dikerjakan jika feedback IT admin menunjukkan prompt UAC terlalu sering memblokir support. Memerlukan Windows Service ringan atau scheduled task privileged untuk menangkap desktop `Winlogon` saat `DesktopState` mendeteksi switch desktop.
