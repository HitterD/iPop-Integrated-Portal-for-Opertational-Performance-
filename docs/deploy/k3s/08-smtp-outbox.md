# Outbox email (SMTP): urutan migrasi dan rollback

Berlaku untuk perubahan "SMTP outbox recovery" (migrasi `20261202140410_SmtpOutboxRecovery`). Tabel `EmailOutbox` dipakai
reset password; email lain tidak lewat outbox.

## Apa yang berubah

- Antarpengirim versi baru, `UPDATE` bersyarat (lease) mencegah dua pengirim mengambil baris yang sama. Versi lama
  tidak menghormati lease dan tidak boleh berjalan bersamaan dengan versi baru.
- Hasil dibedakan: **terkirim**, **sementara** (retry dengan jeda 1, 2, 4, 8, 15 menit, maksimal 8 kali), **permanen**
  (5xx selain masalah login, atau penerima tidak terbaca; tidak diulang), **ambigu** (koneksi putus atau habis waktu
  setelah isi email dikirim, atau hasil tidak bisa dicatat setelah server menerima; **tidak** diulang otomatis),
  **kedaluwarsa** dan **digantikan** (tautan reset yang lama; tidak dikirim). Batas waktu diperiksa sesudah antrean/pacer
  dan lagi setelah koneksi/login SMTP, sebelum mulai handoff; email yang sudah masuk tahap pengiriman tidak bisa ditarik
  kembali. Permintaan untuk akun yang sama diproses berurutan. Token, audit, dan email disimpan bersama; jika enqueue
  gagal, tautan yang sebelumnya masih berlaku tetap berlaku. Email lama yang sedang dikirim tidak dicoba lagi jika
  SMTP kemudian menolak sementara.
- Masalah login atau server (SMTP belum diisi, 530/534/535/538, tidak terjangkau) menghentikan putaran itu dan membuat
  loop menunggu `IdleSeconds`; baris lain tidak memakai jatah percobaan pada putaran itu. Jika SMTP belum diisi,
  tidak ada jatah percobaan yang dipakai. Masalah autentikasi yang lama tetap dapat menghabiskan jatah secara bertahap.
- `LastError` dan log hanya berisi kode status (`smtp-451`, `smtp-550`, `ambiguous-after-send`, `bad-recipient`), tanpa
  alamat, isi, atau token.
- Tidak ada jaminan "tepat satu kali" di SMTP. Baris ambigu butuh keputusan manusia (pengguna minta tautan baru).

## Konfigurasi `Email:Outbox` (opsional, divalidasi saat start)

| Kunci | Bawaan | Batas |
|---|---|---|
| `BatchSize` | 20 | 1-200 |
| `Concurrency` | 1 | 1-16 |
| `MaxPerMinute` | 80 | 1-6000 |
| `IdleSeconds` | 15 | 1-300 |
| `LeaseSeconds` | 120 | 60-3600 |

Bawaan sama dengan laju lama (batch 20 per 15 detik = 80 per menit); tidak ada kenaikan beban ke server email tanpa
persetujuan. Nilai lebih tinggi dipakai hanya di lab dengan SMTP palsu. Batas laju berlaku **per proses**: satu pengirim
per anggaran laju (API berjalan satu replika, lihat di bawah). Pertahankan `Concurrency=1` di produksi: penundaan
karena masalah server berlaku per loop, bukan lintas replika atau loop paralel.

## Urutan rilis (maju)

1. Sebelum sync, pastikan API di target benar-benar **satu replika dengan strategi `Recreate`**
   (`deploy/k8s/apps/ipop-base/api.yaml`), dan tidak ada proses lain yang mengirim dari DB itu (termasuk host Windows
   atau deployment lain). Jangan gunakan `RollingUpdate`, jalankan kedua versi berdampingan, atau force-delete pod.
   Jika node tidak terjangkau dan proses lama belum terbukti berhenti, jangan lanjut sebelum node/aksesnya diisolasi.
2. Jalankan sync Argo lengkap (produksi menggunakan sync manual). Job `ipop-migrate` (wave 0) memakai `--migrate-only`
   dan `Workers__Outbound=false`: tidak ada consumer kedua. Migrasi menambah 5 kolom nullable dan 1 indeks
   (`IF NOT EXISTS`); API lama tetap satu-satunya consumer selama migrasi.
3. Wave 1 mengganti Deployment. `Recreate` menunggu pod lama berhenti sebelum memulai pod baru. Verifikasi satu pod
   dengan revisi baru dan tidak ada pod lama. Jangan lewati job migrasi dengan selective sync API. Jika pod lama mati
   sebelum sempat mencatat SMTP yang sudah diterima, skema tambahan tidak bisa mengenali pengiriman lama tersebut.

## Rollback (kembali ke versi lama)

Versi lama mengirim setiap baris dengan `SentAt IS NULL`, `Attempts < 8`, dan `NextAttemptAt` sudah lewat. Baris yang sedang
dikirim saat pengirim baru berhenti belum berstatus final, jadi versi lama akan mengirimnya lagi walaupun server mungkin
sudah menerimanya. **Skrip SQL saja tidak aman selama pengirim baru masih berjalan**: ia bisa mulai mengirim baris baru
atau memperbarui baris setelah skrip selesai. Urutannya wajib:

1. **Tahan sync dan hentikan semua consumer.** Pastikan tidak ada sync Argo yang sedang berjalan dan tidak ada proses
   yang akan mengembalikan replika; produksi sync manual, tetapi jika target memakai auto-sync/self-heal, nonaktifkan
   melalui konfigurasi pengendalinya dahulu. `kubectl -n ipop scale deploy/ipop-api --replicas=0`, lalu pastikan
   `kubectl -n ipop get pods -l app.kubernetes.io/name=ipop-api` kosong. Hentikan juga semua host lain yang memakai
   DB itu. Jangan force-delete: jika node putus, pastikan proses lama berhenti atau isolasi node sebelum lanjut.
   Cadangkan database. Jangan mulai versi lama dulu.
2. Jalankan `deploy/sql/smtp-outbox-finalize-inflight-before-rollback.sql` (satu transaksi, aman diulang). Baris in-flight
   ditandai ambigu dan dipagari dengan `Attempts = 8`. Email dengan batas waktu yang belum dikirim juga dipagari:
   worker lama tidak membaca `ExpiresAt`, jadi pengguna perlu meminta tautan baru. Klaim yang belum mulai, tanpa batas
   waktu, dilepas. `old_worker_reachable_but_unsafe` harus **0** (cek kandidat saat ini maupun yang baru jatuh tempo nanti).
3. Dengan consumer masih berhenti, terapkan `Down` EF dari `20261202140410_SmtpOutboxRecovery` ke
   `20261127021549_ChatAllowMemberMentionAll`, menggunakan image/assembly versi baru dan SQL yang telah ditinjau.
   Job `--migrate-only` biasa hanya maju. `Down` memagari baris yang berbahaya sebelum menghapus indeks dan 5 kolom
   sebagai pertahanan tambahan, **bukan** pengganti langkah 1. Verifikasi versi skema sebelum lanjut.
4. Sinkronkan revisi lama dengan tag API dan job migrasi versi lama; jangan sync lagi dengan image baru yang akan
   menerapkan ulang migrasi. Pulihkan satu replika `Recreate` dan verifikasi hanya consumer versi lama yang berjalan.

Baris yang dipagari perlu ditinjau manual (`LastError`, `Attempts = 8`). Jangan menurunkan `Attempts` untuk
"mengirim ulang": itu bisa menggandakan email atau mengirim tautan kedaluwarsa. Versi lama tidak tahu tenggat reset;
perlindungan kedaluwarsa hanya berlaku pada baris yang punya `ExpiresAt` selagi versi baru berjalan. Baris bawaan dari
versi lama tidak punya metadata itu; periksa backlog lama sebelum rilis. Setelah downgrade, minta pengguna membuat
permintaan reset baru bila perlu; jangan lepas pagar baris yang telah difinalisasi.

## Bukti dan batas

Diuji di lab terisolasi (PostgreSQL 17, SMTP loopback palsu, data sintetis). Migrasi `Up` menjaga baris format lama.
Pada 14 baris uji, ada empat baris berbahaya yang sudah bisa dipilih worker lama sebelum rollback, serta satu in-flight
yang baru jatuh tempo nanti. Setelah skrip finalisasi (dijalankan dua kali) dan `Down`, tidak ada kandidat berbahaya;
worker lama hanya melihat tiga baris yang aman. Jalur `Down` langsung juga memagari kandidat pada lab tanpa consumer.
Tes SMTP menahan balasan setelah DATA, menyuntikkan kegagalan DB sebelum/sesudah pencatatan, dan menahan koneksi
sampai tautan kedaluwarsa. Belum diuji: SMTP/TLS nyata, antrean produksi, push/realtime, dan rollback di cluster.
Skrip tidak dijalankan pada data produksi.
