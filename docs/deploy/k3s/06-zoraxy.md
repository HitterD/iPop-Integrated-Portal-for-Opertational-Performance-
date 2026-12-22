# Zoraxy (192.168.2.2) — setting saat cutover

Selama uji coba **jangan ubah apa pun** di Zoraxy: uji langsung lewat http://ipop.192.168.2.89.nip.io.
Kerjakan ini hanya pada hari cutover ([07-cutover.md](07-cutover.md)).

Login: http://192.168.2.2:8000

## 1. Proxy rule iPop (inti)

**HTTP Proxy → Create Proxy Rule** (atau edit yang sudah ada kalau domain iPop sudah ada di Zoraxy):

| Kolom | Isi |
|---|---|
| Proxy Type | Sub-domain |
| Matching Keyword / Domain | `ipop.santos.co.id` |
| Target IP Address or Domain Name with port | `192.168.2.89:443` |
| Proxy Target require TLS Connection | **dicentang** |
| Skip TLS Validation | **dicentang** (Traefik memakai sertifikat bawaan) |
| Require Basic Auth | tidak |

Lalu buka rule itu → **Edit**:
- **Allow WebSocket**/**Bypass WebSocket Origin Check**: biarkan default (WebSocket otomatis didukung — dipakai chat, notifikasi, panggilan).
- **Custom Headers**: **jangan tambah** `X-Forwarded-Proto`/`X-Forwarded-For` — Zoraxy sudah mengirimnya, dan duplikat
  membuat ONLYOFFICE error -4 (masalah lama di NPM). Traefik di cluster hanya mempercayai header dari 192.168.2.2.
- Max upload: kalau ada opsi batas ukuran body, set ≥ 600 MB (lampiran mail sampai 500 MB).

> **Wajib upstream HTTPS (ditemukan 2026-11-09).** Jaringan Nutanix antara VM cluster dan LAN lain diam-diam
> memutus koneksi **HTTP biasa** yang membawa file program Windows (`.exe`, `.msi`, juga di dalam `.zip` tanpa
> kompresi): transfer berhenti di ~128 KB lalu menggantung. Contoh: installer Notifier 67 MB dari cluster berhenti
> di 12 MB. Lewat HTTPS (atau SMB) tidak terjadi. Karena itu Zoraxy → cluster **harus** `192.168.2.89:443` + TLS.
> Lalu lintas antar-pod di dalam cluster tidak terdampak.

## 2. Sertifikat + paksa HTTPS

1. **TLS / SSL certificates** → upload sertifikat `ipop.santos.co.id` (sama dengan yang sekarang di NPM 192.168.2.3:
   file `.crt`/fullchain dan `.key`), atau pakai ACME kalau domainnya publik.
2. Halaman **Status** (Global Settings):
   - **Use TLS to serve proxy request** → ON (port 443)
   - **Force redirect HTTP to HTTPS** → ON

Menu **Redirection Rules** tidak perlu diisi.

## 3. DNS

Ubah DNS internal `ipop.santos.co.id` dari **192.168.2.3** (NPM lama) ke **192.168.2.2** (Zoraxy).
TTL pendek (300 detik) sehari sebelumnya supaya perpindahan cepat.

## 4. Media panggilan (tidak lewat Zoraxy)

Sinyal LiveKit lewat Zoraxy di path `/rtc` (rule di atas sudah mencakupnya). Media suara/video **langsung**
dari PC user ke node LiveKit:

| Port | Tujuan |
|---|---|
| UDP 50000–50600 | 192.168.2.88 dan 192.168.2.112 |
| TCP 7881 | 192.168.2.88 dan 192.168.2.112 |
| UDP 3478 (STUN) | 192.168.2.88 dan 192.168.2.112 |

Dalam satu LAN tidak ada yang perlu dibuka. Kalau ada firewall antar subnet/site (misalnya Karawang, Jatibening,
Semarang), minta port di atas dibuka dari subnet-subnet itu ke dua IP tersebut.

**Cadangkan port LiveKit di node (disarankan, tidak wajib).** Rentang port otomatis kernel (32768–60999) mencakup
50000–50600, jadi program lain di node bisa sementara mengambil port LiveKit. LiveKit lalu mencoba port berikutnya,
sehingga panggilan tetap jalan, tetapi jumlah port untuk peserta berkurang. `prepare-node.sh` memasang setelan ini di
node baru. Untuk node yang sudah jalan, di ipop-01 dan ipop-02 (langsung aktif, tanpa restart):

```bash
sysctl net.ipv4.ip_local_port_range net.ipv4.ip_local_reserved_ports   # cek; kalau reserved sudah berisi, gabungkan dengan koma
echo 'net.ipv4.ip_local_reserved_ports = 50000-50600' | sudo tee /etc/sysctl.d/91-ipop-livekit-ports.conf
sudo sysctl -p /etc/sysctl.d/91-ipop-livekit-ports.conf
```

Rollback: `sudo rm /etc/sysctl.d/91-ipop-livekit-ports.conf && echo | sudo tee /proc/sys/net/ipv4/ip_local_reserved_ports`
(atau isi lama, kalau sebelumnya tidak kosong). Kalau `rtc.port_range` diubah lagi, ubah juga setelan ini.

## 5. Cek setelah setting

```text
https://ipop.santos.co.id                   → halaman login iPop
https://ipop.santos.co.id/healthz           → {"status":"ok"}
https://ipop.santos.co.id/onlyoffice/       → mengarah ke .../welcome/
```
Saya akan mengetes chat realtime, panggilan, ONLYOFFICE, upload, dan Sign in with iPop dari iDesk.

## Rollback

Edit rule `ipop.santos.co.id` → Target kembali ke alamat lama (atau kembalikan DNS ke 192.168.2.3). Selesai dalam 1 menit.

## Alamat PC yang dilihat API (client address)

Rantai: PC → Zoraxy (192.168.2.2) → Traefik (hostNetwork di tiap node, hanya mempercayai Zoraxy) → pod API.
API memakai `ClientAddress` (`src/IPop.Api/Notifier/ClientAddress.cs`): bila peer-nya termasuk `Notifier__TrustedProxies__*`
(`deploy/k8s/apps/ipop-base/config.yaml`: pod network `10.42.0.0/16`, Zoraxy, NPM lama, 3 node), alamat PC = hop `X-Forwarded-For` paling kanan yang **bukan** proxy tepercaya (Traefik menambahkan alamat Zoraxy di ujung
rantai; bagian kiri yang ditulis klien tidak pernah sampai). `X-Real-IP` hanya dipercaya bila rantai `X-Forwarded-For` kosong
(gaya NPM) dan bukan alamat proxy, tidak pernah bila bertentangan dengan rantai (klien bisa mengirimnya sendiri). Alamat ini dipakai
audit/sesi, daftar PC Notifier, dan deteksi "browser di PC yang sama dengan Notifier" (jeda Web Push + banner senyap).
Tanda salah: semua orang tampak berasal dari 192.168.2.2 / 10.42.x.x di Admin → Sessions atau daftar Devices. Perbaikan: tambahkan
alamat/CIDR peer pod API itu ke `Notifier__TrustedProxies__N`, jangan hardcode di kode.

