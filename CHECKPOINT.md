# CHECKPOINT — BIGIS #8 (`feat/notifier-native-capture`)

- **Branch:** `feat/notifier-native-capture` (dari `main` `7555609`, tidak menyentuh `hotfix/notifier-remote-182`)
- **Status:** **TAHAN / ON HOLD (2026-12-16)** — SPIKE + DESAIN selesai (base spike SHA `ee62fe8a24ce66dbd5adebb6e2bd1ac73f1e34d5`). Owner sedang menimbang alternatif RustDesk (uji 1-2 hari). Fase 0/1 belum dimulai, `src/IPop.Notifier/` belum disentuh, dan PR belum dibuka sampai ada keputusan lanjutan atau pembatalan dari BIGIS.

## Yang Sudah Selesai Dikerjakan
1. **Prototipe terisolasi (`spikes/notifier-native-capture/`):**
   - `Win32/Monitors.cs`: Per-Monitor DPI v2 + enumerasi monitor + virtual bounds.
   - `D3D/D3D11Native.cs` & `D3D/GpuColorConverter.cs`: GPU `ID3D11VideoProcessor` konversi & scaling `BGRA8 -> NV12` tanpa readback CPU pada jalur HW.
   - `Capture/WgcCapturer.cs` & `Capture/DxgiCapturer.cs`: WGC per-monitor (`CreateForMonitor`), WGC composite `"All"` (`StartAll`), `IsCursorCaptureEnabled`, dan DXGI Desktop Duplication pembanding.
   - `Encode/SinkWriterH264Encoder.cs` (+ `MfNative.cs`, `MfH264Encoder.cs` untuk `--mf-diag`): Zero-copy D3D11 Hardware H.264 encoder via `IMFSinkWriter` (`MFCreateSinkWriterFromMediaSink`) + custom COM `MemH264Sink` / `MemStreamSink` menghasilkan Annex-B + IDR interval.
   - `LiveKit/LiveKitSpikeClient.cs`: Publisher `EncodedVideoSource` (`EncoderBackendPreEncoded`) + pembanding raw `VideoSource` (`OpenH264`) + subscriber loopback stats.
2. **Benchmark & Verifikasi Terukur (Docker `livekit/livekit-server:v1.13.11 --dev`, sesi RDP 1-monitor `1872x953`, Intel Graphics, 14 logical cores):**
   - Verifikasi kursor (`--verify-cursor`): **PASS** (`252 px` diff di posisi kursor lama & baru).
   - WGC + MF HW H.264 `1080p60` (`--pub-only`): Push **59,5 fps**, Outbound **59,0 fps**, Pipe **0,54 ms**, HW Enc **0,67 ms**, CPU **1,06%**, RAM **236,5 MB**. External `--sub-only`: **62,0 fps decoded, 0 dropped**.
   - WGC + `livekit_ffi` raw `VideoSource` (`OpenH264` SW): Pipe **3,98 ms**, CPU **5,92%** (~5,6x lebih boros CPU).
   - DXGI + MF HW H.264 `1080p60`: Outbound **60,0 fps**, Pipe **0,79 ms**, CPU **1,70%**.
   - Synthetic `2560x1440@60`: Outbound **60,0 fps**, Pipe **0,66 ms**, Enc **0,87 ms**, CPU **1,48%**.
   - Simulated `"All"` 2-Monitor (`4480x1440 GPU -> 1920x616@60`): Outbound **60,0 fps**, Pipe **0,69 ms**, Enc **0,94 ms**, CPU **1,62%**.
3. **Pengukuran Ukuran & Analisis Desain:**
   - Dependensi `Livekit.Rtc.Dotnet` v0.1.8 (`Apache-2.0`) + `Google.Protobuf` (`BSD-3-Clause`): **+26,26 MB raw / +11,32 MB zip**.
   - Laporan lengkap & rencana integrasi 5 fase di [spikes/notifier-native-capture/REPORT.md](spikes/notifier-native-capture/REPORT.md).

## Yang Masih Perlu Dilanjutkan Setelah Approval Owner
1. **Fase 0:** Rebase ke `main` setelah `hotfix/notifier-remote-182` merge; test `CaptureSpike.exe` di console fisik 2-monitor (`2560x1440` + `1920x1080`) + verify decode H.264 di browser viewer WebView2 (`Ui/remote-viewer.js`) via room staging (perlu token/secret staging).
2. **Fase 1–4:** Integrasi ke `src/IPop.Notifier/` di belakang feature flag (`Remote:NativeCaptureEnabled`), proses worker terisolasi + fallback otomatis ke WebView2, fast switch monitor + opsi `"All"`.
