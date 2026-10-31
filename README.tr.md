<div align="center">

<img src="docs/images/icon.png" width="128" height="128" alt="ServerDesk ikonu">

# ServerDesk

**Yönettiğin tüm sunucular için tek masa.**<br>
SSH, RDP, SFTP, veritabanları, Docker ve Kubernetes; macOS ve Windows için tek bir yerel uygulamada. Sırlar şifreli kasada, Production'da emniyet kemeri takılı.

[![CI](https://github.com/osmanarabaci/ServerDesk/actions/workflows/ci.yml/badge.svg)](https://github.com/osmanarabaci/ServerDesk/actions/workflows/ci.yml)
![Platformlar](https://img.shields.io/badge/platformlar-macOS%20%C2%B7%20Windows-0A84FF)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)
![Avalonia 12](https://img.shields.io/badge/Avalonia-12-8B44AC)
[![Lisans: MIT](https://img.shields.io/badge/lisans-MIT-34C759)](LICENSE)

[**İndir**](https://github.com/osmanarabaci/ServerDesk-releases/releases/latest) · [Özellikler](#özellikler) · [Güvenlik](#güvenlik) · [Kaynaktan derleme](#kaynaktan-derleme) · [English](README.md)

<br>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/servers-dark.png">
  <img src="docs/images/servers-light.png" alt="Sağlık değerleriyle ServerDesk sunucu envanteri" width="900">
</picture>

</div>

## Özellikler

| | |
|---|---|
| **Envanter** | Yüzlerce sunucu; gruplar, etiketler, favoriler, ortamlar (Production, Staging, Development, Test) ve anında arama. |
| **Terminal** | Sekmelerde SSH oturumları, tam xterm terminali. Açık sekmeleri workspace olarak kaydedip sonra geri yükle. |
| **Uzak Masaüstü** | Paketle gelen FreeRDP ile yerleşik RDP oturumları. |
| **SFTP** | Sürükle-bırak destekli iki panelli dosya aktarımı. Her aktarım SHA-256 ve boyutla doğrulanır, çakışmalarda sorulur. |
| **Komut Merkezi** | Kayıtlı ve şablonlu komutları çalıştır, geçmişi tut, kritik komutları çalışmadan önce yakala. |
| **Sağlık** | SSH (Linux) ve WinRM (Windows) üzerinden ajansız CPU, RAM ve disk ölçümü; 5 dakikada bir tarama, 24 saatlik geçmiş. |
| **Veritabanları** | SQL Server, PostgreSQL ve MySQL; doğrudan ya da SSH tüneliyle. Varsayılan olarak salt-okunur. |
| **Docker** | Herhangi bir SSH sunucusundaki container'lar: loglar, ayrıntılar, başlat, durdur, yeniden başlat, sil ve içeride kabuk. |
| **Kubernetes** | kubeconfig'deki context'ler: pod'lar, loglar, rollout restart, ölçekleme ve pod terminali. |

<table>
  <tr>
    <td width="50%">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/images/dashboard-dark.png">
        <img src="docs/images/dashboard-light.png" alt="Dikkat gerektiren sunucuları listeleyen Dashboard">
      </picture>
      <p align="center"><b>Dashboard</b>: dikkat gerektirenler tek bakışta</p>
    </td>
    <td width="50%">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/images/critical-dark.png">
        <img src="docs/images/critical-light.png" alt="Kritik komuttan önce sunucu adını isteyen onay">
      </picture>
      <p align="center"><b>Emniyet kemeri</b>: Production'da kritik komut için sunucu adını yaz</p>
    </td>
  </tr>
  <tr>
    <td width="50%">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/images/docker-dark.png">
        <img src="docs/images/docker-light.png" alt="Production sunucusunda loglarıyla Docker container'ları">
      </picture>
      <p align="center"><b>Docker</b> SSH üzerinden, sunucuda ajan yok</p>
    </td>
    <td width="50%">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/images/kubernetes-dark.png">
        <img src="docs/images/kubernetes-light.png" alt="Durum, yeniden başlatma ve loglarıyla Kubernetes pod'ları">
      </picture>
      <p align="center"><b>Kubernetes</b> doğrudan kubeconfig'den</p>
    </td>
  </tr>
</table>

## Güvenlik

- **Şifreli kasa.** Parolalar, SSH anahtarları ve passphrase'ler tek bir taşınabilir dosyada durur; Argon2id ile türetilen anahtar altında AES-256-GCM ile şifrelenir. Sunucu listesi kasadaki kayıtlara yalnızca kimlikle başvurur. Biçim [docs/vault-format.md](docs/vault-format.md) dosyasında belgelenmiştir; aynı kasa macOS'te ve Windows'ta açılır.
- **İstediğin an kilitle.** <kbd>⌘L</kbd> / <kbd>Ctrl+L</kbd> kasayı kilitler. Kasa kilitliyken arka planda sır gerektiren hiçbir şey çalışmaz.
- **İlk kullanımda güven.** SSH host anahtarları, RDP sertifikaları ve veritabanı sertifikaları bir kez gösterilir ve kasaya sabitlenir. Değişen bir anahtar bağlantıyı durdurur ve nedenini söyler.
- **Production emniyet kemeri.** Kritik komutlar (`rm -rf`, `shutdown`, `systemctl restart`, `DROP`, …) ve Production sunucu, container ve cluster'lardaki yıkıcı işlemler önce sunucu adını yazmanı ister. Kendi kalıplarını da ekleyebilirsin.
- **Varsayılan salt-okunur.** Veritabanı oturumları salt-okunur başlar; sen kapatana kadar değişiklikler geri alınır.

> [!NOTE]
> Bunlar uyarı ve hata azaltma katmanlarıdır; sunucuların kendi yetki denetiminin yerine geçmez.

## İndir

Kurulum paketleri [Releases sayfasında](https://github.com/osmanarabaci/ServerDesk-releases/releases/latest) yayımlanır; uygulama kendini oradan günceller.

| Platform | Paket |
|---|---|
| macOS (Apple Silicon) | `ServerDesk-osx-arm64-Setup.pkg` (`~/Applications` içine kurulur, yönetici parolası gerekmez) |
| Windows 10/11 (x64) | `ServerDesk-win-x64-Setup.exe` |

> [!IMPORTANT]
> Paketler henüz kod imzalı değil. macOS'te `.pkg`'yi bir kez aç ve **Bitti**'yi seç (*Çöp Sepetine Taşı*'yı değil); ardından **Sistem Ayarları → Gizlilik ve Güvenlik**'te engellenen paketin yanındaki **Yine de Aç**'a bas. Windows'ta SmartScreen'de **Ek bilgi → Yine de çalıştır**'ı seç.

## Kaynaktan derleme

Gereksinimler: [.NET SDK 10](https://dotnet.microsoft.com/download) ve Node.js 22 (terminalin web dosyaları için). macOS'te RDP için ayrıca `brew install freerdp` gerekir.

```bash
npm ci --prefix src/ServerDesk.App/Terminal/web
dotnet run --project src/ServerDesk.App
```

Testleri çalıştır (yerel test hedefleri çalışmıyorsa entegrasyon testleri kendini atlar):

```bash
dotnet test --solution ServerDesk.slnx
```

<details>
<summary>Proje yapısı</summary>

| Yol | İçeriği |
|---|---|
| `src/ServerDesk.Core` | Alan modeli, kasa biçimi, kritik komut kuralları, sağlık kuralları |
| `src/ServerDesk.Infrastructure` | SSH, SFTP, RDP (FreeRDP shim), veritabanları, Docker, Kubernetes, SQLite |
| `src/ServerDesk.App` | Avalonia arayüzü ve view model'ler |
| `tests/` | Birim, arayüz (headless Avalonia) ve entegrasyon testleri; Docker ve kind test hedefleri |
| `build/` | İkonlar, README görselleri, macOS ve Windows kurulum betikleri |

</details>

Bu README'deki ekran görüntüleri `build/readme/make-readme-images.sh` ile uydurma verilerden üretilir.

## Lisans

ServerDesk [MIT Lisansı](LICENSE) ile yayımlanır.

Kurulum paketleri, kendi lisanslarıyla gelen üçüncü taraf bileşenler içerir; bunlar her paketteki `THIRD-PARTY-NOTICES` dosyasında listelenir. macOS paketi FreeRDP'nin Homebrew bağımlılıklarını içerir; bunların bir kısmı (ffmpeg, x264, x265) GPL lisanslıdır.
