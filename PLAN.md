# StalkerPlayer — Windows 11 Stalker IPTV İstemcisi Planı

> Bu program bir **oynatıcıdır**: portal aboneliği, kanal veya içerik sağlamaz.
> Kullanıcı kendi portal URL + MAC adresini girer. Repo'ya gerçek portal/MAC/token yazılmaz.

## 1. Hedef

Windows 11'de Stalker (Ministra) protokolüyle:

- **Canlı TV** — kategori (genre) ağacı, kanal listesi, arama, EPG gösterimi
- **Filmler (VOD)** — kategori, poster grid'i, detay, oynatma
- **Diziler (Series)** — kategori, sezon/bölüm seçimi, kaldığın yerden devam

İlk sürümde olmayanlar: PWA/web sürümü, Smart TV/Android, Xtream/M3U kaynakları,
21 dil i18n, bulut senkron, çoklu profil, indirici (sonraki fazlara bırakıldı).

## 2. Teknoloji Kararları

| Konu | Seçim | Not |
|---|---|---|
| Runtime | **.NET 10 LTS** (LTS, güncel) | SDK yerelde `.dotnet/` altına kurulur (bkz. §8) |
| UI | **WPF** | Mica/Fluent görünüm için ileride `WPF-UI` paketi eklenebilir; spike'ta gereksiz |
| MVVM | `CommunityToolkit.Mvvm` | `[ObservableProperty]`, `[RelayCommand]` |
| Video | **libmpv** (`libmpv-2.dll`, shinchiro build) + el yazısı P/Invoke | Hazır NuGet wrapper yerine sadece gerekli fonksiyonlar; sürüm/hash sabitlenir |
| Gömme | `HwndHost` + `wid` | Videonun üstünde XAML OSD olmaz (airspace); kontroller videonun altında |
| Ağ/JSON | `HttpClient` + `System.Text.Json` | Kaynak üretimli (source-gen) serializer ile hızlı parse |
| Veri | `Microsoft.Data.Sqlite` | Portal ayarı, katalog önbellek, favoriler, izleme geçmişi/resume; arama için FTS5 |

Alternatif (spike başarısız olursa): **LibVLCSharp** (hazır `VideoView`, aynı HWND/airspace
sorunu var ama entegrasyonu hazır). OSD'nin videonun üstünde olması şart olursa:
mpv render API + D3D11 swapchain (çok daha karmaşık, son çare).

## 3. Mimari

```
StalkerPlayer/
├── Core/        Modeller: Portal, Category, Channel, VodItem, Series, Episode, EpgEntry
├── Stalker/     StalkerClient (handshake/profile/katalog/create_link/EPG)
│                StalkerSession (token yaşam döngüsü, retry)
├── Player/      MpvNative (P/Invoke), MpvHost (HwndHost), MpvController (event thread + komutlar)
├── Storage/     SQLite şema+migration, portal ayarları, katalog cache, favoriler, resume
└── UI/          Views + ViewModels (Ana pencere, Canlı TV, Filmler, Diziler, Ayarlar)
```

Bağımlılık yönü: UI → Stalker/Player/Storage → Core. Katmanlar arası sadece Core modelleri akar.

## 4. Stalker Protokol Akışı (implementasyon gerçekleri)

1. **handshake** — `portal.php?type=stb&action=handshake&token=<varsa>&prehash=<SHA1(MAC)>&JsHttpRequest=1-xml`
   - `Cookie: mac=AA:BB:...`, MAG tarzı bir `User-Agent`
   - Cevap çoğu panelde `{"js":{"token":"...","random":"..."}}`, bazılarında düz JSON → **ikisini de parse et**
   - `prehash` bazı panellerde zorunlu
2. **get_profile** — handshake token'ı ile; `metrics` JSON'ında `model=MAG250` gönderilir
   - `status: 1` = bloklu, `status: 2` = kullanıcı adı/şifre gerekli → `do_auth`, sonra `get_profile?auth_second_step=1`
3. **Katalog** — her içerik tipi için kategori + sayfalı liste (`p=1..`, `total_items`):
   - Canlı: `type=itv&action=get_genres` / `get_ordered_list`
   - Film: `type=vod&action=get_categories` / `get_ordered_list`
   - Dizi: `type=series&action=get_categories` / `get_ordered_list`
   - Dizi detayı portala göre değişir: bazısında `type=series`, bazısında `type=vod&action=get_movie_info` sezon/bölüm döner
4. **create_link** — oynatmadan **hemen önce** çağrılır (URL'ler kısa ömürlü, saklanmaz):
   - `cmd` alanı önekli gelir: `ffmpeg`, `ffrt`, `ffrt3`, `ffrt4`
   - Normalleştirme: ilk boşluktan sonrasına bak; `http(s)://...` ise direkt URL,
     `/media/...` veya `?token=...` ise portal köküne göre çöz (`portal.php` eki atılmış taban)
   - `ffrt4://...` doğrudan oynatılamaz (portal-içi sahte URL), panelden çözülmesi gerekir
5. **Token hatası HTTP 200 ile gelir** ("Invalid token" metni vb.) → bir kez re-handshake + retry
6. **EPG** — `type=itv&action=get_epg_info&ch_id=...` (MVP sonrası)

Kullanılacak header'lar aynı zamanda VLC/mpv'ye stream isteğinde de gönderilir:
`User-Agent`, `Cookie`, gerekirse `Referer`.

## 5. Aşamalar (sıra önemli)

### Aşama 0 — libmpv spike ✅ TAMAMLANDI (18 Ara 2026)
- `HwndHost` child HWND + `wid` ile libmpv gömme; `loadfile` ile tek test yayınını oynat
- MPV ayarları: `hwdec=auto-safe`, `keep-open=yes`, `input-default-bindings=no`
- **Sonuç:** Build başarılı (0 hata). `--autoplay=<url>` ile Mux test yayını (HLS)
  WPF penceresinde oynatıldı, `time-pos` olayı ilerledi, ekran görüntüsüyle doğrulandı.
  Kapatma: önce event thread durdurulup sonra `mpv_terminate_destroy` — çıkış kodu 0, crash yok.
- Kalan manuel test (kullanıcı): pencere resize, fullscreen, karışık-DPI monitör.
- Not: Dev DLL 117,6 MB olduğundan süreç WS ~500 MB ölçüldü; release'de stripli build'e geçilecek.
- **Karar: WPF + libmpv P/Invoke yolu ile devam.**

### Aşama 1 — Stalker protokolü (UI'sız) ✅ TAMAMLANDI (18 Ara 2026)
- `Core/PortalConfig.cs` — MAC normalizasyon, endpoint/BasePath çözümü, göreli URL çözümleme
- `Core/StalkerPlaybackCommand.cs` — cmd önek normalleştirme (ffmpeg/ffrt/ffrt3; ffrt4 sahte URL tespiti)
- `Stalker/StalkerClient.cs` (+ `.Catalog.cs`) — MAG250 UA + cookie, SHA1 prehash,
  handshake (`js` sarmalı açma, dizi/object), get_profile (status 1/2 → do_auth), kategoriler,
  sayfalı get_ordered_list, create_link, get_short_epg
- `Stalker/StalkerSession.cs` — auth yaşam döngüsü + "Invalid token" (HTTP 200 metin) durumunda re-auth retry
- `ProtocolTest/` — sahte portal (FakePortal) fixture testleri: **44/44 PASS**
  (MAC, prehash, js unwrap, sayfalama, göreli cmd çözümü, auth retry, do_auth, playback header'ları)
- **Canlı doğrulama ✅ (18 Ara 2026):** Kullanıcının kendi portalıyla
  `.\.dotnet\dotnet.exe run --project ProtocolTest -- "<portalUrl>" "<MAC>"` koşuldu:
  handshake + get_profile OK, canlı/film/dizi kategorileri ve ilk sayfalar geldi,
  canlı + film `create_link` ikisi de oynatılabilir bağlantı üretti.

### Aşama 2 — Canlı TV MVP ✅ TAMAMLANDI (18 Ara 2026)
- `UI/ViewModels/MainWindowViewModel.cs` — MVVM: portal ayarları, kategoriler, sayfalı kanal
  listesi, "Daha Fazla Yükle", yüklü kanallarda arama filtresi, çift tıkla oynat
- `UI/Views/MainWindow.xaml` — üstte ayar çubuğu, solda kategori listesi, sağda video +
  kanal listesi, altta kontroller/durum
- `Storage/PortalConfigStore.cs` — portal ayarları DPAPI (CurrentUser) ile şifreli saklanır
  (`%AppData%\StalkerPlayer\portal.dat`); açılışta otomatik yüklenir
- Oynatma: `create_link` → `MpvController.SetStreamHeaders` (MAG UA + cookie + referer) → mpv
- Doğrulama: build 0 hata/uyarı, fixture 44/44, `--autoplay` spike regresyonu yeni arayüzde de oynuyor
- **Canlı doğrulama ✅ (18 Ara 2026):** Kullanıcı uygulamadan bağlanıp kategorileri yükledi
  ve kanala çift tıklayarak canlı yayını izledi (ekran görüntüsüyle doğrulandı).

### Aşama 3 — Filmler (VOD) ✅ TAMAMLANDI (18 Ara 2026)
- Bölüm sekmeleri eklendi: **Canlı TV / Filmler** (`EnumToBooleanConverter` + RadioButton)
- ViewModel genelleştirildi: tek liste altyapısı iki bölümde de çalışıyor
  (kategoriler, sayfalı liste, arama filtresi, çift tıkla oynat)
- Film listesinde poster kolonu + Yıl/Puan kolonları ve seçili öğenin detay satırı
  (yıl • puan • süre + açıklama); canlıda aynı kolonda kanal logosu görünür
- Oynatma: `type=vod` create_link + aynı playback header'ları
- Doğrulama: build 0 hata/uyarı, fixture 44/44, GUI açılışı ve sekme geçişleri doğrulandı
- **Canlı doğrulama ✅ (18 Ara 2026):** Kullanıcı film kategorilerinden film oynattı.
  Gelen geri bildirimle düzeltildi: gerçek poster alanı `screenshot_uri` (kökten çözülür)
  ve panellerin gönderdiği "N/A" yer tutucuları boş sayılıyor.
- **Canlı doğrulama ✅ (güncelleme):** Kullanıcı ekran görüntüsünde posterlerin geldiğini
  ve filmin oynadığını doğruladı.
- Poster grid'i ve resume Aşama 5'te

### Aşama 4 — Diziler ✅ TAMAMLANDI (18 Ara 2026)
- Sekmelere **🎞️ Diziler** eklendi; seçili dizide altta Sezonlar/Bölümler paneli açılır
- `Stalker/StalkerClient.Series.cs` iki panel varyantını destekler:
  normal dizi (`type=series`, sezonun `series` alanından bölümler) ve
  VOD-dizisi (`type=vod`, `is_season`/`is_episode` filtreli); ikisi de "8697:8697" tipinde
  iki noktalı id'leri dener. Bölüm oynatma: `create_link(type=vod, series=<bölüm>)`
- `Core/SeriesModels.cs` — SeriesSeason / SeriesEpisode modelleri
- Yıl alanı tam tarih gönderirse sadece yıl gösteriliyor (kullanıcı geri bildirimi)
- Doğrulama: build 0 hata/uyarı, fixture **44/44 PASS** (iki dizi varyantı + bölüm linki)
- **Canlı doğrulama ✅ (18 Ara 2026):** Kullanıcı dizilerde sezon/bölüm panelinden
  bölüm oynattı (ekran görüntüsüyle doğrulandı). Kaldığın yerden devam Aşama 5'te.

### Aşama 5 — Kalıcılık ve cilâ ✅ TAMAMLANDI (18 Ara 2026)
- `Storage/WatchStore.cs` — SQLite (`%AppData%\StalkerPlayer\stalkerplayer.db`):
  favoriler, resume kayıtları, görüntülenen öğelerin katalog önbelleği.
  Portal anahtarı MAC'in SHA-256 özeti (düz MAC veritabanına yazılmaz).
- **Favoriler:** listede ☆/★ butonu + **★ Favoriler** sekmesi; canlı/film/dizi karışık
  listeden oynatılır, dizi favorisinde sezon/bölüm paneli açılır.
- **Resume:** film ve bölüm oynatmalarında konum 10 sn'de bir + pause/durdur/kapatışta yazılır;
  tekrar oynatınca kaldığın yerden devam eder, listede "Kaldığın" kolonunda görünür.
- **EPG:** canlı kanal seçince detay satırında sonraki programlar (`get_short_epg`).
- **Posterler:** `DecodePixelWidth` + BitmapImage cache'i (`ImageUrlConverter`),
  liste sanaldır ve sayfalar zaten 14'erli geliyor.
- Kapsam notu: Tam katalog (39bin+ film) senkronu portal istek yükü yüzünden yapılmadı;
  bunun yerine görüntülenen öğeler cache'leniyor. Poster **grid** görünümü ve
  parental lock ileride istenirse eklenebilir.
- Doğrulama: build 0 hata/uyarı (SQLitePCLRaw güvenlik güncellemesi dahil), fixture 44/44
  (WatchStore favori/resume + EPG testleri dahil), GUI açılışı doğrulandı.
- **Kalan:** kullanıcının canlı testi (favori ekle/çıkar, filmde yarıda kesip kaldığın yer).

### Aşama 6 — IPTVnator paritesi: keşif, watchdog, arama/senkron, tam EPG, ebeveyn kilidi ✅ (24 Ara 2026)
- **Portal keşfi + modları** (`Core/PortalMode`, `PortalDiscoveryService`): adaylar
  `portal.php → server/load.php → stalker_portal/server/load.php` sırayla yoklanır;
  token'sız veri = Simple, çıpalanmış auth-failure + handshake doğrulaması = Full.
  Mod + çözülmüş endpoint profil kaydında saklanır; kanonik adres çevrimdışıyken hata,
  panel adresi simple yedeğiyle kaydedilir. Bağlantıda auth hatası olursa bir kez
  yeniden keşif (lazy repair). Düz metin auth-failure artık tam-gövde eşleşmesiyle
  sınıflandırılır (WAF/proxy alt-dizgi tuzaklarına karşı, IPTVnator dersi).
- **Watchdog** (`StalkerSession`): full portalda `init=1` ping + `watchdog_timeout`
  temposu (profilde ilan edilen, 30–3600 sn kısılır; ilk gecikme `timeslot`), hatalar
  ölümcül değil, auth hatasında oturum yenilemesi.
- **Arama + tam katalog senkronu**: arama önce yerel kopyaya (tamamlanmış senkron
  varsa), yoksa portal-side `search=` parametresine gider (350 ms debounce).
  `CatalogSyncService` sayfa sayfa, tek istek + uyumlu bekleme (200–900 ms+jitter) ile
  çeker; sayfa + konum tek transaction; yarıda kalan kaldığı sayfadan devam eder.
  Canlıda önce `get_all_channels`. Yerel arama: her sözcük adda geçmeli.
- **Tam EPG**: `get_epg_info&period=168` toplu rehber oturum başına bir kez çekilir;
  "şu an oynayan" yoksa `get_short_epg` ile birleştirilir; gün başlıklarıyla listelenir.
- **Ebeveyn kilidi**: PBKDF2 PIN (4–8 rakam), kategori bazlı kilitler portal başına
  SQLite'da; aktifken kategoriler/öğeler/favoriler/yerel arama sonuçları gizlenir,
  tek iz "N kategori kilitli — PIN gir" satırı. Her açılışta ve 15 dk hareketsizlikte
  kilitlenir; kapatma/değiştirme mevcut PIN olmadan yapılamaz; 5 yanlış PIN = 30 sn bekleme.
- **ViewModel bölündü**: `MainWindowViewModel` (905 satır) → çekirdek + `.Portals` /
  `.Catalog` / `.Playback` / `.ParentalLock` partial dosyaları (davranış korundu).
- Doğrulama: build 0 hata/uyarı, fixture **72/72 PASS** (44 eski + 28 yeni: keşif
  simple/full/WAF/yedek/kanonik, simple oturum, watchdog init ping, toplu EPG +
  birleşim, get_all_channels, portal/yerel arama, senkron durumu, PIN, kilit dışlama,
  mod kalıcılığı), GUI açılışı ekran görüntüsüyle, `--autoplay` spike regresyonu canlı.

- **Canlı kesintisinde uygulama düzeyi yeniden bağlanma:** bazı portallarda (ör. kmx) aynı
  linkin `play_token`'ı ikinci bağlantıda reddedildiği için FFmpeg reconnect'i yetmiyor;
  akış donunca/EOF olunca taze `create_link` ile en fazla 6 kez (artan beklemeyle) yeniden
  bağlanılıyor. Donma tespiti mpv'nin kendi `pause` bildiriminden ayrı, kullanıcının
  bilinçli molasını izliyor (mpv veri açlığında kendiliğinden pause bildiriyor).
- **Canlı MPEG-TS erken kesilmesi (IPTVnator #2749 / PR #2750 düzeltmesinin karşılığı):**
  bazı sağlayıcılar Content-Length'siz TS yanıtını erken kapatıyor; FFmpeg premature-end
  görüp EOF dönüyordu, kanal 12–40 sn'de bir düşüyordu. Artık canlı TS yüklemelerinde
  per-load `stream-lavf-o=reconnect=1,reconnect_streamed=1,reconnect_delay_max=1` +
  `cache-secs=0.5` + `demuxer-max-back-bytes=0` (yalnız `.ts`/`extension=ts`, HLS/VOD hariç;
  loadfile argüman düzeni senkron komutla denenip reddedilirse eski düzene/property'e düşer).

## 6. Bilinen Riskler / Karar Noktaları

- **Airspace:** Native child pencere XAML'ın hep üstünde. Çözüm: kontroller video altı panelde;
  fullscreen'de gerekirse `AllowsTransparency` overlay Window (odak/DPI sorunlarına dikkat).
- **Event thread:** `mpv_wait_event` ayrı thread'de bloklanır; property olayları
  `Dispatcher.InvokeAsync` ile ViewModel'e aktarılır. `time-pos` olaylarını kendin kıs (kayıt throttle'ı bizde).
- **libmpv dağıtımı:** DLL sürümü + hash sabitlenir, lisans dosyası pakete eklenir, güncelleme elle yapılır.
- **Panel varyasyonları:** Token'sız çalışan paneller, `sn`/seri numarası isteyen paneller,
  düz JSON vs `js` sarmalı. Client bunlara toleranslı yazılır, tek panele göre optimize edilmez.

## 7. Çalışma Kuralları

- Gerçek portal URL/MAC/token hiçbir dosyaya/log'a yazılmaz; testlerde `example.test` ve sahte JSON kullan.
- Her aşama build + çalıştırma ile doğrulanır; spike bu kuralın ilk uygulamasıdır.
- Küçük tek-amaçlı dosyalar (~300 satır hedef), MVVM'de code-behind sadece view mantığı içerir.

## 8. Ortam

- Bu makinede .NET **runtime** 10 var ama **SDK yok**; `dotnet-install.ps1` ile
  SDK 10 bu klasör altındaki `.dotnet\` dizinine kurulur (yönetici gerekmez, `-Channel 10.0`).
- libmpv: shinchiro Windows build'inden `libmpv-2.dll` indirilir, `Player\native\` altına konur,
  build çıktısına kopyalanır.

