# MissionPlanner-Avalonia Yol Haritası (Roadmap)

Bu belge, Aralık 2026 kapsamlı denetimi (backend uyumluluğu, kasma/performans, güvenlik, platformlar arası uyumluluk ve UI/UX) sonrasında tamamlanan sertleştirmelerin ardından kalan yapısal iyileştirmeleri ve yeni özellik önceliklerini sıraya koyar.

---

## Faz A — Kısa Vade: Gerçek Donanım Doğrulaması ve Kalan Altyapı Temizliği (Öncelik: Yüksek)

1. **Gerçek Donanım (Cube Black / Pixhawk) & CI Doğrulaması**
   - `fix/audit-hardening` dalını `main`'e PR olarak açıp GitHub Actions matrisinde (`win-x64`, `linux-x64`, `osx-arm64`, `osx-x64`) derleme + test doğrulaması almak.
   - Gerçek Cube Black üzerinde USB bağlama/çıkarma, parametre indirme (MAVFTP + fallback), HUD/Harita kararlılığı, Accel/Compass kalibrasyonu ve arm'lı bağlantı kesme uyarısını doğrulamak.
2. **`ConfigPlannerView` Ölü Ayarların Temizlenmesi veya Bağlanması**
   - Şu an `Settings.Instance` içine yazılıp uygulama tarafından okunmayan ~32 ölü ayarı (harita önbelleği, HUD yazı tipi/renkleri, ses/uyarı tercihleri vb.) ya aktif olarak bağlamak ya da kullanıcıyı yanıltmamak için UI'dan kaldırmak.
3. **Arka Plan `DispatcherTimer` & Yaşam Döngüsü Optimizasyonu**
   - `MainWindow.axaml` içinde açılışta oluşturulan tüm ekranların (FlightData, FlightPlanner, Setup, Config, Simulation, Help) yalnızca aktif sekmedeyken timer çalıştırmasını sağlamak (`IsEffectivelyVisible` veya `IActivatableViewModel` sözleşmesiyle).
   - Açılışta iki kez oluşturulan `ConfigParamLoadingViewModel` örneğini tekilleştirmek.
4. **Harita (`FlightPlannerMap`) Sürükleme & Yeniden Çizim Optimizasyonu**
   - Waypoint sürüklerken oluşan 3×–41× gereksiz yeniden çizimleri throttle/debounce ile 60 Hz altına indirmek.
   - Büyük görevlerde ve uzun telemetri izlerinde O(N²) track/poligon kurulumunu artımlı güncellemeye çevirmek.

---

## Faz B — Orta Vade: Cross-Platform Parite ve Gelişmiş Özellikler (Öncelik: Orta)

1. **macOS Apple Silicon (`osx-arm64`) Video Desteği**
   - `osx-arm64` paketlerinden x86_64 `libvlc.dylib` çıkarıldı; Apple Silicon üzerinde yerel `arm64` LibVLC (veya GStreamer/AVFoundation) köprüsünü eklemek.
2. **Multi-Link / Çoklu Araç Desteği (PR #30'dan seçici uyarlama)**
   - Aynı anda birden fazla MAVLink bağlantısı (ör. ana telemetri + ikincil UDP/TCP veya takip aracı) ve araçlar arası hızlı geçiş.
3. **MAVFTP Görev & Parametre Aktarımı İyileştirmeleri**
   - Büyük görev/fence/rally dosyalarının MAVFTP üzerinden hızlı indirme/yükleme desteği.
   - `LogBrowseView` içinde çok büyük `.bin` (100 MB+) dosyaları için artımlı/indeksli okuma ve mesaj tipi değişiminde tablo yenileme.
4. **macOS & Linux Joystick (HID) Desteği**
   - Windows dışındaki platformlarda (macOS IOKit/HID, Linux `/dev/input/js*` veya `evdev`) yerel kumanda/joystick desteği.
5. **Linux Paketleme (`.deb` / AppImage)**
   - `release.yml` içine Linux için `.deb` ve/veya `.AppImage` üretimi + udev/dialout grubu kurulum notları eklemek.

---

## Faz C — Uzun Vade: Upstream Senkronizasyonu ve Test Kapsamı

1. **Upstream `external/MissionPlanner` Submodule Güncellemesi**
   - Submodule'ü güncel ArduPilot/MissionPlanner commit'ine çekip `Directory.Build.targets` uyumluluk yamalarını doğrulamak.
   - `log4net` ve `SixLabors.ImageSharp` gibi transitive CVE uyarılarını upstream veya merkezi `Directory.Packages.props` üzerinden temizlemek.
2. **Headless Avalonia UI & Mock MAVLink Entegrasyon Testleri**
   - `Avalonia.Headless.XUnit` ile kritik ekranların (FlightData, FlightPlanner, ConfigRadio, InstallFirmware, LogBrowse) sahte MAVLink akışıyla çökme/sızıntı testlerini CI'a eklemek.
3. **Erişilebilirlik, Klavye Kısayolları ve Tema Tutarlılığı**
   - macOS (`Cmd`) ve Windows/Linux (`Ctrl`) kısayollarının tutarlı çalışması, koyu/açık tema kontrast kontrolü ve yüksek DPI ölçekleme doğrulaması.
