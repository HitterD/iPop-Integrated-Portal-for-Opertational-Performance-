# Secret dan dari mana asalnya

Tidak ada satu pun password di git. Semua dibuat oleh `bootstrap/secrets.sh` sebagai Kubernetes Secret.
Untuk melihat/ubah nanti: lihat bagian "Mengganti secret" di bawah.

## Diambil dari prod lama (harus sama, supaya tidak ada yang rusak)

Di PC prod lama, nilai ada di dua tempat:
- `C:\Users\IT12\orca\workspaces\ipop-rescue\src\IPop.Api\appsettings.Local.json`
- User secrets: `C:\Users\IT12\AppData\Roaming\Microsoft\UserSecrets\ipop-api-dev\secrets.json`

| Ditanya `secrets.sh` | Kunci di file lama | Kenapa harus sama |
|---|---|---|
| Jwt:Key | `Jwt.Key` (user secrets / Local) | kalau beda, semua orang ter-logout dan link tanda-tangan lama mati |
| Smtp:Password | `Smtp.Password` | kirim email (lupa password, notifikasi). Bisa juga diubah lewat **Admin › Email** |
| Synology:ServiceAccount:Password | `Synology.ServiceAccount.Password` | akses NAS (file, lampiran, rekaman, backup) |
| Push:VapidPublicKey / VapidPrivateKey | `Push.*` | kalau beda, semua langganan notifikasi browser/Windows harus daftar ulang |
| IDesk:ClientSecret | user secrets `IDesk:ClientSecret` | tiket iDesk + webhook |
| Hris:ApiKey | user secrets `Hris:ApiKey` | sinkron karyawan dari HRIS |
| Oidc:Clients:0:ClientSecret | `Oidc.Clients[0].ClientSecret` | "Sign in with iPop" di iDesk |
| Fcm:ApiKey | `Fcm.ApiKey` | push Android |
| Firebase service-account.json | file `C:\ipop-ops\firebase\service-account.json` | push Android |
| SMTP untuk alert | sama dengan Smtp:Password | email peringatan cluster |

## Dibuat baru oleh skrip (tidak perlu Anda isi)

| Secret | Isi |
|---|---|
| `ipop/ipop-db-app` | password user database `ipop` (acak) |
| `ipop/livekit-keys` | API key + secret LiveKit baru (acak) |
| `ipop/onlyoffice-jwt` + `ipop-staging/onlyoffice-jwt` | JWT secret ONLYOFFICE (acak, sama di kedua namespace) — lihat bagian di bawah |
| `monitoring/grafana-admin` | password admin Grafana — **ditampilkan sekali**, simpan di password manager |
| `argocd/argocd-initial-admin-secret` | password admin Argo CD — ditampilkan oleh `install-argocd.sh` |

## Dari akun GitHub (langkah 4 di 01-yang-perlu-anda-lakukan.md)

| Secret | Token |
|---|---|
| `argocd/repo-ipop` | fine-grained, Contents: Read-only |
| `ipop/ghcr` | classic, `read:packages` |

## Mengganti secret

Contoh: password SMTP berganti.
```bash
kubectl -n ipop patch secret ipop-api-secrets --type merge \
  -p "{\"stringData\":{\"Smtp__Password\":\"$(read -r -s -p 'Password baru: ' p; echo "$p")\"}}"
kubectl -n ipop rollout restart deploy/ipop-api
```
(Untuk SMTP lebih mudah lewat **iPop › Admin › Email**, tanpa restart.)

Token GitHub kedaluwarsa (tahunan):
```bash
kubectl -n ipop delete secret ghcr && bash ~/ipop/deploy/k8s/bootstrap/secrets.sh      # hanya membuat yang hilang
kubectl -n argocd delete secret repo-ipop && bash ~/ipop/deploy/k8s/bootstrap/install-argocd.sh
```

## Sertifikat key ring DataProtection (`ipop-dp-cert`, `ipop-dp-cert-env`)

Key ring DataProtection (yang mengenkripsi password NAS pengguna, password SMTP, dan kunci OIDC) disimpan di
database. Tanpa sertifikat, siapa pun yang memegang dump/backup DB bisa membukanya. Dengan secret ini, kunci baru
dienkripsi dengan sertifikat yang **tidak** ada di database.

- File: `dp.pfx` + `dp-pfx-password.txt` (dibuat 2026-11-05, berlaku s.d. 2036). Simpan salinannya di tempat yang
  sama dengan secret k3s lain — tanpa PFX ini kunci baru tidak bisa dibuka lagi.
- Pasang per namespace:

```bash
kubectl create secret generic ipop-dp-cert -n <ns> --from-file=dp.pfx=dp.pfx
kubectl create secret generic ipop-dp-cert-env -n <ns> \
  --from-file=DataProtection__KeyCertificatePassword=dp-pfx-password.txt
kubectl rollout restart deploy/ipop-api -n <ns>
```

- Kunci lama (dibuat sebelum sertifikat dipasang) tetap terbaca sampai kedaluwarsa; kunci baru otomatis terenkripsi.
- Jangan pernah hapus `ipop-dp-cert` dari namespace yang sudah memakainya: kunci yang dienkripsi dengannya tidak
  bisa dibuka lagi (semua pengguna harus memasukkan ulang password NAS).

## ONLYOFFICE JWT (`onlyoffice-jwt`) — one-time step before the Files security release

Since audit item 62 (B-2) the ONLYOFFICE docserver runs with `JWT_ENABLED=true`. The docserver and the API
read the same value from Secret `onlyoffice-jwt` (key `secret`): the API signs every editor config with it and
rejects save callbacks that are not signed with it. Staging uses the prod docserver, so `ipop-staging` needs a
copy of the same value. The value is never in git; Argo CD only references the Secret by name.

Someone with `kubectl` on the cluster runs this once, **before** Argo CD syncs the release (BIGIS cannot):

```bash
bash ~/ipop/deploy/k8s/bootstrap/secrets.sh        # idempotent: only creates what is missing
kubectl -n ipop get secret onlyoffice-jwt           # check: exists
kubectl -n ipop-staging get secret onlyoffice-jwt   # check: exists
```

Without the script, the same two commands by hand:

```bash
S="$(head -c 64 /dev/urandom | base64 | tr -dc 'A-Za-z0-9' | head -c 48)"
kubectl -n ipop create secret generic onlyoffice-jwt --from-literal=secret="$S"
kubectl -n ipop-staging create secret generic onlyoffice-jwt --from-literal=secret="$S"
unset S
```

- Created before the sync: the sync restarts `onlyoffice` and `ipop-api` with the secret. Nothing else to do.
- Created after the sync: restart once so the pods read it:
  `kubectl -n ipop rollout restart deploy/onlyoffice deploy/ipop-api && kubectl -n ipop-staging rollout restart deploy/ipop-api`
- While the Secret is missing the editor shows "The document editor is not set up yet" and the docserver refuses
  unsigned requests. The rest of iPop is not affected.
- Editors that are open at the switch close once (owner approved). Rotating the value later does the same:
  patch both namespaces with the same new value, then run the restart above.

## Admin bootstrap (`ipop-admin-bootstrap`) — only for a brand-new database

The migrate Job (`ipop-migrate`, Argo CD Sync hook) runs on every sync. It applies migrations and reference
data (roles, permission codes, presets, project templates). It **never** changes an existing user: it does not
reset the `ipopadmin` password, active flag, lockout or roles, and it does not grant roles to anyone. Demo data
runs only when the API is in Development; the container is Production.

The `ipopadmin` account is created only when it does **not** exist yet, with the password from Secret
`ipop-admin-bootstrap` (key `password`, read as `Bootstrap__AdminPassword`) and "must change password" on. There is
no built-in password. When the Secret is missing and the account is missing, the Job logs a warning, skips the
account and still succeeds. A password shorter than 16 characters is treated the same way: warning, account skipped. Argo CD only references the Secret by name (`optional: true`); the value is never in git.

On prod and staging `ipopadmin` already exists, so this Secret is not needed there. For a fresh install, before the
first sync:

```bash
P="$(head -c 64 /dev/urandom | base64 | tr -dc 'A-Za-z0-9' | head -c 24)"
kubectl -n <ns> create secret generic ipop-admin-bootstrap --from-literal=password="$P"
echo "$P"   # store it in the password manager, then: unset P
```

- Sign in as `ipopadmin` with it once; iPop forces a new password.
- After the account exists, delete the Secret: `kubectl -n <ns> delete secret ipop-admin-bootstrap`. Changing the
  Secret later has no effect on an existing account; rotate the password in iPop (change password, or /admin ›
  reset password by another Admin).
- Local Development: set `$env:Bootstrap__AdminPassword` before the first start on an empty database. An existing
  local `ipopadmin` keeps the password it has.
