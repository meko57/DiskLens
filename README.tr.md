# DiskLens

<img src="assets/logo/disklens-256.png" alt="DiskLens logosu" width="96" height="96">

[English README](README.md)

[![License: PolyForm Noncommercial 1.0.0](https://img.shields.io/badge/license-PolyForm%20Noncommercial%201.0.0-blue)](LICENSE)
[![Platform: Windows x64](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D4?logo=windows&logoColor=white)](#installer)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)](global.json)
[![Version 1.1.0](https://img.shields.io/badge/version-1.1.0-brightgreen)](Directory.Build.props)
[![Buy Me a Coffee](https://img.shields.io/badge/Buy%20Me%20a%20Coffee-meko57-FFDD00?logo=buymeacoffee&logoColor=black)](https://buymeacoffee.com/meko57)

Windows için hızlı ve bellek dostu bir disk alanı analizcisi. Ağaç harita (treemap) içerir.

<p align="center">
  <img src="docs/screenshots/tr-light.png" alt="DiskLens örnek bir klasörü tarıyor: klasör ağacı, treemap ve dosya türü istatistikleri (açık tema)" width="49%">
  <img src="docs/screenshots/tr-dark.png" alt="DiskLens koyu temada, örnek klasörün en büyük dosyalarıyla" width="49%">
</p>

<sub>Ekran görüntüleri gerçek veri değil, boş yer tutucu dosyalardan oluşan örnek bir klasörü gösterir.</sub>

- **Hızlı tarama:** Yönetici modunda NTFS MFT doğrudan okunur. Normal modda `NtQueryDirectoryFileEx` (FileIdExtd) ile paralel, work-stealing tarama yapılır.
- **Kompakt bellek:** struct-of-arrays düğüm deposu (~100 B/düğüm, GC dışı sanal bellek).
- **Canlı güncelleme:** USN journal (yönetici) veya `ReadDirectoryChangesW` kullanılır.
- **Treemap:** squarified yerleşim + SIMD cushion gölgelendirme.
- **Arayüz:** Türkçe, İngilizce, İspanyolca, Fransızca, Basitleştirilmiş Çince, Hintçe ve Brezilya Portekizcesi (makine çevirisi; düzeltmelere açığız). İlk açılışta Windows görüntüleme dilini izler (dilin yoksa İngilizce). Ayarlardan istediğiniz zaman değiştirilebilir.

## Derleme

PATH'teki `dotnet` SDK'sız bir x86 kurulumuna gidiyor olabilir. Betik her zaman `C:\Program Files\dotnet\dotnet.exe` kullanır.

```powershell
.\build.ps1 build
.\build.ps1 test
.\build.ps1 run
.\build.ps1 publish
```

Yönetici gerektiren testler (MFT, USN) yükseltilmiş PowerShell'de çalışır:

```powershell
.\build.ps1 test -Admin
```

Yönetici doğrulamasının tamamı (yönetici testleri ve Bench `elevated-check`: C:\ ve D:\ için MFT taraması, MFT ile Dir karşılaştırması, USN canlı kontrolü) tek komutla çalışır. Günlükler `artifacts\admin-check\` klasörüne yazılır:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\admin-check.ps1
```

## Kurulum dosyası

DiskLens'i başka bilgisayarlara kurmak için tek dosyalık bir kurulum programı üretilir:

```powershell
.\build.ps1 installer
```

- Çıktı `dist\DiskLensSetup.exe`, SHA-256 özeti `dist\DiskLensSetup.exe.sha256` dosyasındadır. Betik kurulum dosyasını geçici bir test klasöründe kurup kaldırarak sınar. Paketleme belirlenimlidir: aynı uygulama dosyaları ve aynı kurulum çekirdeğinden her seferinde birebir aynı dosya çıkar. Ancak yeniden derlemede derleyici çıktısı değişebildiği için SHA-256 her derlemede farklı olabilir.
- Kurulum programı NativeAOT ile derlenir. Bu yüzden derleme bilgisayarında Visual Studio ya da Build Tools'un **C++ ile masaüstü geliştirme** bileşeni gerekir. Hedef bilgisayarda gerekmez.
- Hedef bilgisayarda .NET kurulu olması gerekmez (çalışma zamanı dosyanın içindedir). Yönetici izni de gerekmez.
- x64 Windows 10 ve 11 içindir. ARM64 Windows 11'de x64 öykünmesiyle çalışır.
- Kurulum yeri `%LOCALAPPDATA%\Programs\DiskLens` klasörüdür ve kurulum yalnızca o kullanıcı içindir. Başlat menüsüne, isteğe bağlı olarak masaüstüne kısayol eklenir. Aynı adda size ait bir kısayol varsa (ör. taşınabilir bir kopyaya giden) ona dokunulmaz. Ayarlar `%APPDATA%\DiskLens` klasöründe tutulur.
- Kurulum dosyasını **yönetici olarak çalıştırmayın**. Yönetici olarak açılırsa DiskLens o yönetici hesabına kurulur. Kurulum bunu söyler ve onay ister. Bu durumda DiskLens kurulumdan sonra otomatik başlatılmaz.
- Güncellemek için yeni sürümün kurulum dosyasını çalıştırın. Aynı kurulum yeri kullanılır, ayarlar korunur. Kurulum klasöründe açık bir program (ör. içinde açık bir komut penceresi) varsa kurulum bunu söyler. O programı kapatıp **Yeniden Dene**'ye basın.
- Kaldırmak için **Ayarlar > Uygulamalar > Yüklü uygulamalar > DiskLens > Kaldır** yolunu izleyin (ya da kurulum klasöründeki `Uninstall.exe` dosyasını çalıştırın). "Ayarlarımı da sil" işaretlenirse ayarlar da silinir. Kurulum klasörüne sizin koyduğunuz dosyalar silinmez. Klasör o dosyalarla kalır ve sonraki kurulum aynı klasörü kullanır.
- Sessiz kullanım: `DiskLensSetup.exe /S [--dir <klasör>] [--no-desktop-shortcut] [--launch]` ve `Uninstall.exe /S [--remove-settings]`. `Uninstall.exe` iş bitince döner ve gerçek sonucu çıkış kodu olarak verir. Bu yüzden kaldırmanın hemen ardından kurulum çalıştırılabilir. Çıkış kodları: 0 tamam, 1 hata, 2 iptal, 3 DiskLens açık (ya da kurulum klasörü başka bir program tarafından kullanılıyor), 4 bozuk kurulum dosyası, 5 yetersiz alan, 6 geçersiz klasör, 7 başka bir kurulum çalışıyor, 8 sürüm düşürme reddedildi, 9 geçersiz komut satırı, 10 kurulu değil. Günlük dosyası `%TEMP%\DiskLensSetup.log`.

> **SmartScreen uyarısı:** Dosya kod imzalı olmadığı için Windows ilk açılışta "Windows kişisel bilgisayarınızı korudu" uyarısını gösterebilir. **Ek bilgi**'ye, ardından **Yine de çalıştır**'a tıklayın. Dosyanın bozulmadığını `Get-FileHash DiskLensSetup.exe -Algorithm SHA256` çıktısını `.sha256` dosyasındaki özetle karşılaştırarak doğrulayabilirsiniz.
>
> **Kod imzalama:** İmzalamak isterseniz paketlenmiş son dosyayı, yani `dist\DiskLensSetup.exe`'yi imzalayın (`signtool sign ...`). Kurulum imzalı dosyayı tanır. Paketlemeden önce kurulum çekirdeğini imzalamayın: paketleyici imzalı çekirdeği reddeder. İmzadan sonra `.sha256` dosyasını yeniden üretin.
>
> **DLL yerleştirme koruması:** Kurulum dosyası genellikle İndirilenler klasöründen çalıştırılır. Kurulum, bulunduğu klasördeki DLL'leri (ör. oraya bırakılmış sahte bir `kernel32.dll` ya da `bcrypt.dll`) yüklemez. Tüm sistem DLL'leri yalnızca System32'den yüklenir. Bu, bir uçtan uca testle denetlenir.

## Yapı

| Klasör | İçerik |
|---|---|
| `src/DiskLens.Core` | Veri modeli (NodeStore), Win32/NT interop, tarama sözleşmeleri, istatistik, biçimlendirme, referans tarayıcı |
| `src/DiskLens.Engines.Dir` | Paralel dizin tarama motoru |
| `src/DiskLens.Engines.Mft` | NTFS MFT okuyucu motoru |
| `src/DiskLens.Live` | USN / ReadDirectoryChanges canlı güncelleme |
| `src/DiskLens.Treemap` | UI'dan bağımsız treemap yerleşimi ve rasterleştirici |
| `src/DiskLens.App` | WinForms uygulaması (`DiskLens.exe`) |
| `src/DiskLens.Setup.Core` | Kurulum motoru: yük (payload) biçimi ve doğrulama, kurma/güncelleme/kaldırma, kayıt defteri, kısayollar |
| `src/DiskLens.Setup` | `DiskLensSetup.exe` / `Uninstall.exe` (TaskDialog arayüzü, NativeAOT ile tek yerel dosya) |
| `tools/DiskLens.Bench` | Ölçüm ve doğrulama CLI aracı |
| `tools/DiskLens.Pack` | Uygulama klasörünü sıkıştırıp kurulum dosyasına ekleyen paketleyici |
| `docs/` | `design.md` (ayrıntılı tasarım) |
| `assets/logo/` | Logo: `disklens.svg` (48 px ve üstü), `disklens-small.svg` (16–40 px), üretilen `DiskLens.ico` ve `disklens-256.png`. Logo değişince `scripts\make-icon.ps1` ile yeniden üretilir (Microsoft Edge gerekir) |

## Lisans

DiskLens **kaynağı açık ama açık kaynak değildir**. [PolyForm Noncommercial 1.0.0](https://polyformproject.org/licenses/noncommercial/1.0.0) lisansı ve ek şartlarla lisanslanmıştır. Tam metin [LICENSE](LICENSE) dosyasındadır (İngilizce, hukuki geçerli metin):

- **Ticari kullanım yasaktır.** Kişisel, hobi, araştırma, eğitim ve hayır amaçlı kullanım serbesttir.
- **Kaynak kodun korunması.** Yeniden lisanslanamaz; lisans ve telif bildirimleri her kopyada kalmalıdır.
- **İsim ve telif bildirimi** korunmalıdır; değiştirilmiş sürümler değiştirildiğini açıkça belirtmelidir.
- **Değiştirilmiş sürümler açıkça paylaşılmalıdır:** değiştirilmiş bir sürümü dağıtırsanız tam kaynağını aynı lisansla yayımlamak zorundasınız.

## Destek

DiskLens işinize yaradıysa geliştirmeyi destekleyebilirsiniz: [buymeacoffee.com/meko57](https://buymeacoffee.com/meko57).
