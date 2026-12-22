# Operasional

## Deploy versi baru

Satu perintah, dari repo, setelah `git commit`:

```powershell
.\deploy\ship.ps1            # 1) ke STAGING: push → tes → image → otomatis live di staging
                              #    → buka http://staging.192.168.2.89.nip.io dan coba
.\deploy\ship.ps1 -Prod      # 2) ke PRODUKSI: commit yang sama persis yang hijau di staging
                              #    → tes → image → tanya "yes" → Sync Argo → tunggu Healthy
.\deploy\ship.ps1 -Status    # apa yang jalan di mana sekarang
```

Aturan yang dijaga skrip (best practice):
- **Staging dulu, selalu.** `-Prod` menolak kalau commit di staging belum punya build hijau.
- **Yang naik ke produksi = yang sudah dites di staging** (fast-forward `main` ke `staging`, bukan build dari laptop).
- **Produksi tidak berubah sendiri.** Argo menandai `ipop` OutOfSync; skrip baru Sync setelah Anda ketik `yes`
  (atau `-Yes`). Tanpa skrip: Argo CD › **ipop** › **SYNC**.
- Tes gagal → tidak ada image, tidak ada yang berubah. Skrip menampilkan tes yang gagal.
- Branch Anda tertinggal dari `main` → skrip berhenti dan bilang `git merge github/main` dulu.

Di balik layar: GitHub Actions **Build and deploy** (tes .NET + JS → image `ipop-api`/`ipop-web` ke GHCR dengan tag
`<branch>-<12 karakter commit>` → tag ditulis ke `deploy/k8s/apps/ipop[-staging]/kustomization.yaml`) → Argo CD:
**job migrasi** → API diganti (± 30–60 detik iPop "menyambung ulang") → Web diganti bergilir (tanpa putus).

Kalau migrasi gagal, Argo berhenti dan API lama tetap jalan — lihat log job `ipop-migrate` di Argo CD.
Untuk rilis yang memperkenalkan SMTP outbox recovery, ikuti [urutan rilis SMTP](08-smtp-outbox.md#urutan-rilis-maju):
API satu replika dengan `Recreate`, tanpa worker lama dan baru berjalan bersamaan.

## Rollback

**Khusus kembali ke versi sebelum SMTP outbox recovery:** jangan gunakan rollback cepat atau langsung ganti tag.
Ikuti [rollback outbox](08-smtp-outbox.md#rollback-kembali-ke-versi-lama): hentikan semua consumer, finalisasi baris,
terapkan EF `Down`, baru nyalakan versi lama. Ini wajib walaupun migrasinya hanya menambah kolom; worker lama tidak membaca lease atau status baru.

Untuk rilis lain yang tidak membutuhkan prosedur migrasi khusus:

**Cara 1 (cepat, dari Argo CD):** ipop → **History and rollback** → pilih versi sebelumnya → **Rollback**.
Argo menonaktifkan auto-sync selama rollback; aktifkan lagi (**Enable auto-sync**) setelah perbaikan di-merge.

**Cara 2 (git):** revert commit `deploy: iPop <tag>` di GitHub (atau ubah kedua `newTag` ke tag lama) → push.

> Rollback image tidak membatalkan migrasi database. Periksa prosedur tiap rilis: perubahan status atau cara membaca
> data bisa membuat rollback image saja tidak aman, bahkan jika skemanya aditif.

## Restart

```bash
kubectl -n ipop rollout restart deploy/ipop-api      # API (± 30–60 detik)
kubectl -n ipop rollout restart deploy/ipop-web      # Web (tanpa putus)
kubectl -n ipop rollout restart deploy/livekit       # panggilan yang sedang jalan akan putus
kubectl -n ipop rollout restart deploy/onlyoffice
```
Atau di Argo CD: klik deployment → titik tiga → **Restart**.

## Mengubah setting iPop

Setting non-rahasia ada di `deploy/k8s/apps/ipop/config.yaml` (git). Ubah → commit → push → Argo menerapkan.
API perlu restart agar membaca setting baru: `kubectl -n ipop rollout restart deploy/ipop-api`.
Rahasia: lihat [03-secrets.md](03-secrets.md#mengganti-secret).

## Update OS / reboot node (satu per satu!)

```bash
kubectl drain ipop-02 --ignore-daemonsets --delete-emptydir-data --timeout=10m   # pindahkan pod keluar
ssh ipop-02 'sudo apt update && sudo apt full-upgrade -y && sudo reboot'
kubectl uncordon ipop-02                                                          # setelah node Ready lagi
```
Tunggu node `Ready` dan Longhorn hijau (semua volume Healthy) sebelum node berikutnya.
Node ipop-01 menjalankan LiveKit: drain di luar jam meeting (LiveKit pindah ke ipop-02, panggilan aktif putus).

## Upgrade k3s

Satu node per waktu, mulai ipop-01:
```bash
sudo K3S_TOKEN=<token> INSTALL_K3S_VERSION=v1.37.x+k3s1 bash -c 'curl -sfL https://get.k3s.io | sh -s - server'
```
Baca release notes k3s dulu; naik satu minor version sekali jalan.

## Backup & restore

| Apa | Kapan | Ke mana | Simpan |
|---|---|---|---|
| Database iPop (pg_dump) | 01:00 WIB | `\\192.168.2.16\sja\SJA SPJ\ICT\backup\ipop-db` | 14 harian + 8 mingguan |
| Snapshot etcd (state cluster) | 00:00 & 12:00 di node, salin 01:30 | `...\ipop-db\etcd` | 14 file terakhir |
| Volume Longhorn | 2 salinan di node berbeda | — | — |
| PostgreSQL | primary + replika di node berbeda | — | — |

> Selama masa uji, backup cluster ditulis ke `...\backup\ipop-db-k3s-test` supaya tidak tercampur/memangkas backup prod
> lama. Saat cutover dipindah ke `ipop-db` dan Scheduled Task Windows "iPop DB backup" dimatikan.

Backup manual sebelum perubahan besar:
```bash
kubectl -n ipop create job --from=cronjob/ipop-db-backup manual-$(date +%Y%m%d%H%M)
```

Restore (mengganti seluruh DB):
```bash
# salin dump dari NAS ke ipop-01, lalu
bash ~/ipop/deploy/k8s/bootstrap/restore-db.sh ipop-20261102-0100.dump
```

## Disk penuh

```bash
kubectl get pv                                    # volume mana
sudo du -xh --max-depth=1 /var/lib | sort -h      # di node: rancher (image), longhorn, ...
sudo k3s crictl rmi --prune                       # hapus image container yang tidak dipakai
```
Volume `ipop-data` bisa diperbesar: ubah `storage: 30Gi` di `apps/ipop/storage.yaml` → push (Longhorn mendukung resize).

## Satu node mati — apa yang terjadi otomatis

Diukur 2026-11-03 dengan mematikan k3s di satu node:

| Node yang mati | API iPop tidak tersedia | Web |
|---|---|---|
| node yang menjalankan API saja | ±40 detik | tetap jalan |
| node yang memegang VIP + API + volume data (kasus terberat) | ±70 detik | putus ±10 detik |

| Komponen | Perilaku |
|---|---|
| VIP 192.168.2.89 | pindah ke node lain dalam ±10 detik (`vip-guard.timer` melepas VIP dari node yang k3s-nya mati) |
| iPop Web | pod lain tetap melayani; Traefik mencoba ulang ke pod sehat |
| iPop API | node dinyatakan mati 20 dtk → pod dipindah 10 dtk → volume ±20–30 dtk → start ±10 dtk |
| PostgreSQL | replika dipromosikan jadi primary |
| DNS cluster (CoreDNS) | 1 per node, tetap jalan |
| LiveKit | pindah ke ipop-02 (kalau ipop-01 yang mati); panggilan aktif putus, panggilan baru jalan |
| Longhorn | volume tetap tersedia dari salinan kedua |
| etcd (cluster) | tetap jalan dengan 2 dari 3 node |

Dua node mati bersamaan = cluster berhenti (etcd butuh mayoritas). Hidupkan salah satunya kembali.

Untuk hitungan detik API harus jalan 2–3 salinan sekaligus — proyek kode terpisah setelah cutover.

## Backup

| Apa | Kapan | Ke mana | Simpan |
|---|---|---|---|
| PostgreSQL — setiap transaksi (WAL) | terus-menerus, maks. 60 detik | S3 Garage di Synology 192.168.2.16, bucket `ipop-db-wal` | 14 hari, restore ke **menit mana pun** |
| PostgreSQL — base backup | 00:30 WIB | sama | 14 hari |
| pg_dump (cadangan kedua, bisa dibuka manual) | 01:00 WIB | `\\192.168.2.16\sja\SJA SPJ\ICT\backup\ipop-db` | 14 harian + 8 mingguan |
| Volume Longhorn (upload iPop, ONLYOFFICE) | 01:15 WIB | S3 bucket `longhorn-backups` | 14 |
| Snapshot etcd (state cluster) | 00:00 & 12:00, salin 01:30 | `...\ipop-db\etcd` | 14 |

Garage berjalan sebagai container `ipop-backup-s3` di Container Manager Synology (`/volume1/docker/ipop-backup-s3`).

Restore ke waktu tertentu (diuji 2026-11-03, hasil identik): buat Cluster baru dengan
`bootstrap.recovery.recoveryTarget.targetTime`, lihat contoh di `deploy/k8s/bootstrap/README.md`.
