# Outbox email (SMTP): urutan migrasi dan rollback

Berlaku untuk perubahan "SMTP outbox recovery" (migrasi `20261202140410_SmtpOutboxRecovery`). Tabel `EmailOutbox` dipakai
reset password; email lain tidak lewat outbox.

## Apa yang berubah

- Satu baris diambil satu worker lewat `UPDATE` bersyarat (lease), jadi dua pod tidak mengirim email yang sama.
- Hasil dibedakan: **terkirim**, **sementara** (retry dengan jeda 1, 2, 4, 8, 15 menit, maksimal 8 kali), **permanen**
  (5xx selain masalah login; tidak diulang), **ambigu** (koneksi putus atau habis waktu setelah isi email dikirim;
  **tidak** diulang otomatis), **kedaluwarsa** dan **digantikan** (tautan reset yang lama; tidak dikirim).
- SMTP belum diisi: email tetap antre, tidak ditandai terkirim.
- `LastError` dan log hanya berisi kode status (`smtp-451`, `smtp-550`, `ambiguous-after-send`), tanpa alamat, isi, atau token.
- Tidak ada jaminan "tepat satu kali" di SMTP. Baris ambigu butuh keputusan manusia (pengguna minta tautan baru).

## Konfigurasi `Email:Outbox` (opsional, divalidasi saat start)

| Kunci | Bawaan | Batas |
|---|---|---|
| `BatchSize` | 20 | 1-200 |
| `Concurrency` | 1 | 1-16 |
| `MaxPerMinute` | 120 | 1-6000 |
| `IdleSeconds` | 15 | 1-300 |
| `LeaseSeconds` | 120 | 60-3600 |

Bawaan produksi tidak berubah dari angka di atas. Nilai lebih tinggi dipakai hanya di lab dengan SMTP palsu; naikkan di
produksi hanya setelah laju server email yang sebenarnya diukur. Batas laju berlaku per proses: satu pengirim per anggaran laju.

## Urutan rilis (maju)

1. Job migrasi berjalan lebih dulu (`--migrate-only`, sudah bagian dari Argo). Migrasi hanya menambah 5 kolom nullable dan
   1 indeks (`IF NOT EXISTS`, aman diulang); baris lama tetap valid dan diproses.
2. Setelah itu pod API diganti seperti biasa. Selama penggantian, pod lama dan baru boleh jalan bersamaan.

## Rollback (kembali ke versi lama)

Versi lama mengirim setiap baris dengan `SentAt IS NULL`, `Attempts < 8`, dan `NextAttemptAt` sudah lewat. Baris yang sedang
dikirim saat pod baru berhenti belum berstatus final, jadi versi lama akan mengirimnya lagi walaupun server mungkin sudah
menerimanya. Karena itu urutannya penting:

1. **Hentikan** semua pod API versi baru (yang menjalankan pengirim outbox). Cadangkan database.
2. Jalankan `deploy/sql/smtp-outbox-finalize-inflight-before-rollback.sql` pada database iPop (satu transaksi, aman diulang):
   baris yang sedang dikirim ditandai ambigu dan Attempts = 8 (di luar jangkauan versi lama); baris yang hanya diklaim
   dilepas leasenya. Baris terakhir keluaran skrip, `old_worker_reachable_but_final_or_inflight`, harus **0**.
3. Jalankan migrasi `Down` (menghapus indeks dan 5 kolom). Penanda `FailureKind` ikut hilang, tetapi Attempts = 8 sudah
   menjaga baris itu dari versi lama.
4. Jalankan versi lama.

Baris ambigu dan permanen perlu ditinjau manual (`LastError`, `Attempts = 8`). Jangan menaikkan `Attempts` kembali untuk
"mengirim ulang" tanpa keputusan: itu bisa menggandakan email.

## Bukti dan batas

Diuji di lab terisolasi (PostgreSQL, SMTP palsu, data sintetis): migrasi pada salinan lab berisi baris format lama,
`Down`, skrip finalisasi (jangkauan versi lama turun dari 5 ke 3 baris pada 8 keadaan uji), crash dengan balasan SMTP
tertahan, tautan reset diganti dan kedaluwarsa. Belum diuji: server SMTP/TLS nyata, antrean besar sampai kosong, push dan
realtime. Skrip ini belum pernah dijalankan pada data produksi.
