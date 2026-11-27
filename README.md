# payment-failure-lab

[English](README.en.md)

Bir ödeme sisteminde paranın kaybolduğu, iki kez çekildiği ya da yoktan var olduğu dokuz durumu gerçek PostgreSQL üzerinde ölçen küçük bir deney projesi. Her senaryo iki (bazen dört) şekilde çalıştırılır: ilk akla gelen korumasız kodla ve bu hatayı kapatan desenle. Sonra para sayılır.

Bu repo şu yazının ölçüm kodudur: [Ödeme sisteminde para nerelerde kaybolur?](https://cahitarslan.com/blog/odeme-sisteminde-para-nerede-kaybolur/)

Bu bir simülasyondur. Gerçek kart verisi ve gerçek banka yoktur. Banka, zaman aşımı ve çökme davranışları bellekte taklit edilir. Veritabanı kısmı ise gerçektir: kilitler, benzersizlik kısıtları ve eşzamanlılık PostgreSQL'in kendisidir.

## Sonuçlar

10 koşunun ortancası. PostgreSQL 16.15, .NET 10, 4 çekirdek, 27 Kasım 2026. Ham veri: [results/results.json](results/results.json), tablo: [results/summary.md](results/summary.md).

| # | Senaryo | Korumasız | Korumalı |
|---|---|---|---|
| 1 | Aynı ödeme 20 kez aynı anda (50 sipariş, 1.000 istek) | 1.000 çekim, 950 fazla. "Önce kontrol et" yöntemiyle bile 348 fazla | Anahtar ve ödeme tek işlemde: 50 çekim |
| 2 | 10 TL bakiyeye 30 adet 1 TL ödeme (20 cüzdan) | 600 ödemenin 600'ü geçti. Ya 551,50 TL yoktan var oldu ya cüzdanlar toplam 400 TL eksiye düştü | Satır kilidi ya da koşullu güncelleme: tam 200 geçti |
| 3 | Aynı iki cüzdan arasında karşılıklı ödeme (400 istek) | 256 ödeme kilitlenmeyle (deadlock) iptal edildi, 28 saniye sürdü | Kimlik sırasıyla kilit: 0 iptal, 0,4 saniye |
| 4 | Banka zaman aşımı, %5'i parayı çektikten sonra (1.000 sipariş) | 50 müşteriden iki kez para çekildi | Referans ve durum sorgusu: 0 |
| 5 | Ödeme ile mesaj arasında çökme, %5 (1.000 sipariş) | 48 sipariş ödendi ama kargoya hiç haber gitmedi | Outbox + inbox: 0 kayıp, 0 çift kargo |
| 6 | Webhook'lar tekrarlı ve karışık sırada (2.600 teslim) | İşyerine 13.075 TL fazla para yazıldı, 501 ödemenin durumu yanlış | Olay kimliği + durum makinesi: 0 |
| 7 | Bir ödemeye aynı anda 20 kısmi iade (20 ödeme) | 200 yerine 377 iade, 177 TL fazla iade | Kilitli toplam: tam 200 |
| 8 | 1 milyon tutarda komisyon ve 3 taksit | double ile 5 oranın 3'ünde 2.716 komisyon 1 kuruş yanlış; tek tek yuvarlanan taksitlerin üçte ikisi toplamı tutmuyor | decimal ve kalanı dağıtma: 0 |
| 9 | Gün sonu mutabakatı | Korumasız akışta 55 fark bulundu | Korumalı akışta yalnız bankanın kendi iptalleri (3) bulundu |

Korumalı varyantların hiçbiri 10 koşunun hiçbirinde hata üretmedi. Testler de bunu her koşuda kontrol ediyor.

## Senaryolar ve desenler

| Dosya | Korumasız | Korumalı |
|---|---|---|
| [S01DuplicateRequests.cs](src/PaymentFailureLab/Scenarios/S01DuplicateRequests.cs) | Her isteği işle; ya da anahtarı önce kontrol et, sonra yaz (Redis tarzı) | `Idempotency-Key` ödemeyle aynı işlemde, `INSERT ... ON CONFLICT DO NOTHING` |
| [S02Overdraft.cs](src/PaymentFailureLab/Scenarios/S02Overdraft.cs) | Bakiyeyi oku, kodda karar ver, yaz | `SELECT ... FOR UPDATE` ya da `UPDATE ... WHERE balance >= amount` |
| [S03Deadlock.cs](src/PaymentFailureLab/Scenarios/S03Deadlock.cs) | Önce ödeyeni, sonra alanı kilitle | İki satırı tek sorguda kimlik sırasıyla kilitle |
| [S04BankTimeout.cs](src/PaymentFailureLab/Scenarios/S04BankTimeout.cs) | Zaman aşımı = başarısız, müşteri tekrar dener | Ödeme başına tek referans, "bilinmiyor" durumu, tekrar denemeden önce bankaya sor |
| [S05DualWrite.cs](src/PaymentFailureLab/Scenarios/S05DualWrite.cs) | Kaydet sonra yayınla / yayınla sonra kaydet | Transactional outbox + tüketicide inbox |
| [S06Webhooks.cs](src/PaymentFailureLab/Scenarios/S06Webhooks.cs) | Her olayı uygula | Olay kimliğini sakla, durum yalnız ileri gider, para yalnız geçişte hareket eder |
| [S07Refunds.cs](src/PaymentFailureLab/Scenarios/S07Refunds.cs) | Önceki iadeleri topla, karşılaştır, ekle | Ödeme satırında kilitli iade toplamı |
| [S08Rounding.cs](src/PaymentFailureLab/Scenarios/S08Rounding.cs) | `double` ve her taksiti ayrı yuvarlama | `decimal` / kuruş cinsinden tam sayı ve kalanı dağıtma |
| [S09Reconciliation.cs](src/PaymentFailureLab/Scenarios/S09Reconciliation.cs) | — | Banka kayıtları ile defteri çekim çekim karşılaştır |

## Çalıştırma

Gerekenler: .NET 10 SDK ve PostgreSQL 16 (ya da Docker).

```bash
docker compose up -d
dotnet test
dotnet run --project src/PaymentFailureLab -c Release -- --runs 10
```

Başka bir sunucu için: `LAB_POSTGRES="Host=...;Username=...;Password=..."`. Tek senaryo: `--only 04-bank-timeout`. Bütün koşu 4 çekirdekte yaklaşık 8 dakika sürüyor; vaktin çoğu PostgreSQL'in kilitlenmeyi fark etmek için beklediği 1 saniyeler.

## Sınırlar

- Hata oranları (%5 zaman aşımı, %5 çökme, %30 tekrarlı webhook) gerçek dünyadan ölçülmüş oranlar değil, mekanizmayı görünür kılmak için seçildi. Gerçekte çok daha seyrek olurlar ama günde milyonlarca işlem yapan bir sistemde seyrek olan her gün olur.
- Eşzamanlılık senaryolarının sonuçları koşudan koşuya değişir (min-max tabloda). Korumalı varyantlar hiçbir koşuda değişmedi.
- Banka taklidi hiçbir gerçek banka API'sinin modeli değil.
- Kod ve ölçümler Claude Code ile birlikte hazırlandı.

## Lisans

[MIT](LICENSE)
