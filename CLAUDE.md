# AIOps MCP Sunucusu (Ajansız)

Kurumsal Windows filosu (~500 sunucu) için ajansız AIOps aracı. LLM'in (vLLM/Qwen, ileride Claude) tool-calling ile canlı tanılama yapmasını sağlayan bir MCP sunucusu. Filoya hiçbir yazılım kurulmaz; Windows erişimi WinRM + JEA üzerinden, tamamen salt-okurdur. İsteğe bağlı entegrasyonlar: Linux (SSH + zorunlu komut), Zabbix ve Grafana (salt-okur API hesabı), SCOM.

## Mimari (değişmez çerçeve)

```
Kullanıcı/SCOM alarmı → LLM → MCP sunucusu (bu repo) → JEA/WinRM → Windows filosu
                                    │                → SSH ForceCommand → Linux sunucular
                                    │                → SCOM (JEA), Zabbix API, Grafana API
                                    ↘ MS SQL (envanter snapshot) + Qdrant (filo araması)
```

- Merkezde **kalıcı olay/log verisi tutulmaz.** Tek kalıcı veri: sunucu başına ~100 KB envanter snapshot'ı (upsert, geçmişsiz).
- Alarm üretimi SCOM'un işidir; bu sistem **reaktif** çalışır (soru/alarm gelmeden filoya paket gitmez). Tek istisna: gece envanter turu.
- Filo tarafındaki tek gereksinim SCCM (veya GPO) ile dağıtılan JEA endpoint; Linux'ta yetkisiz bir hesap ve tek bir betik (`deploy/linux/aiops-reader`), servis/daemon/paket yok. "Client'a kurulum gerekir" sonucu doğuran hiçbir tasarım kararı alma.
- Yapılandırılmamış entegrasyonun (Linux/Zabbix/Grafana) tool'ları LLM'e hiç sunulmaz (`Tools/ToolCatalog.cs`); her tool tanımı her çağrıda context harcar.
- **Domain controller'lar kapsam dışıdır.** JEA virtual account DC'de domain yönetici ayrıcalığıyla çalışır; bu yüzden DC'lere endpoint kurulmaz (register/SCCM scriptleri DC'yi reddeder) ve `resolve_servers` DC'leri döndürmez (LDAP `userAccountControl` 8192 ve RODC için 67108864 hariç; RODC 8192 taşımaz).
- **Firewall ağ katmanında (firewall cihazları) yönetilir.** Hiçbir script veya kurulum adımı Windows Firewall kuralı oluşturmaz/değiştirmez (`New-NetFirewallRule` yasak). Gerekli akışlar ağ ekibine liste olarak verilir (`deploy/README.md` §6).

## Teknoloji yığını

- .NET 10 / C# 14, resmi `ModelContextProtocol` NuGet paketi (C# MCP SDK)
- Transport: HTTP (streamable). stdio yalnızca lokal geliştirme/debug için.
- Uzak erişim: `System.Management.Automation` (PowerShell SDK) + WSMan bağlantıları, JEA endpoint adı: `AIOpsReader`
- Kimlik: gMSA (koda hiçbir credential yazılmaz; bağlantılar servis kimliğiyle kurulur). İki istisna, ikisi de MCP host'ta ACL'li dosyada: Linux SSH anahtarı (yoksa gMSA ile Kerberos) ve Zabbix/Grafana token'ı (bkz. güvenlik değişmezi 3)
- Linux erişimi: Windows'un `ssh.exe`'si, `ArgumentList` ile (kabuk yok), katı host key denetimi; bilinmeyen veya değişen host key reddedilir, asla öğrenilmez
- Depolama: MS SQL Server (`Microsoft.Data.SqlClient`, bağlantı entegre kimlik/gMSA ile — connection string'de kullanıcı/şifre olmaz), Qdrant (envanter özet embed'leri, bge-m3)
- Loglama: Serilog, structured; her tool çağrısı (hedef, parametreler, süre, sonuç boyutu) loglanır
- MCP ucunda kimlik doğrulaması yok (tasarım gereği; config'e secret yazılmaz). Uygulama düzeyindeki tek denetim `Mcp:AllowedClientIps`'tir — boşsa 5100'e erişen herkes filoya okuma erişimi kazanır ve açılışta uyarı loglanır. Webhook'un kendi listesi ayrıdır (`Alerts:AllowedSourceIps`).

## Depo yapısı

```
src/
  AiOps.Mcp/              # MCP host + tool tanımları
    Tools/                # ResolveServers, GetEvents, GetCounters, GetInventory, SearchInventory, RunReadonly, Scom
      Linux/ Zabbix/ Grafana/  # isteğe bağlı entegrasyonlar
    Http/                 # JsonApiClient: token'lı izleme API'leri (yönlendirme izlemez, token'ı maskeler)
    Secrets/              # DPAPI token dosyası okuyucu
    Remoting/             # PSSession havuzu, paralel fan-out, WSMan bağlantı yönetimi
    Inventory/            # toplama, MS SQL upsert (MERGE), Qdrant embed
    Db/                   # şema migration scriptleri (idempotent .sql, DbUp ile)
  AiOps.Contracts/        # tool girdi/çıktı DTO'ları
build.ps1                 # test + self-contained publish + zip (artifacts/AiOpsMcp-<sürüm>.zip)
deploy/
  README.md               # Quick start (8 adım) + referans; ağ akış tablosu §6 (tek doküman)
  Test-AiOpsPrerequisites.ps1  # MCP host: salt-okur ön kontrol (PASS/WARN/FAIL)
  Install-AiOpsMcp.ps1    # MCP host: Windows Service kurulumu/yükseltmesi (gMSA, config birleştirir)
  Uninstall-AiOpsMcp.ps1  # MCP host: servisi kaldırır
  Set-AiOpsSecret.ps1     # MCP host: Zabbix/Grafana token'ını DPAPI ile şifreleyip ACL'li dosyaya yazar
  New-AiOpsSshKey.ps1     # MCP host: Linux SSH anahtarını doğru ACL ile üretir
  SecretFolder.ps1        # ikisinin ve ön kontrolün ortak klasör denetimi (sıradan kullanıcının yazabildiği klasör reddedilir)
  appsettings.Production.example.json  # ortam ayarı şablonu (gerçeği repoya girmez)
  jea/                    # AIOpsReader.psrc/.pssc, Register scripti; Install-JeaEndpoint.ps1 = SCCM'siz dağıtım
  linux/                  # aiops-reader (Linux'taki güvenlik sınırı), install/uninstall, tests/
  sccm/                   # Configuration Baseline tespit + düzeltme scriptleri
  sql/                    # CreateDatabase.sql (collation sabit)
tests/
  AiOps.Mcp.Tests/        # birim testleri (remoting mock'lu)
  AiOps.Mcp.LabTests/     # lab ortamına karşı entegrasyon testleri (CI'da koşmaz)
```

## Komutlar

```bash
dotnet build
dotnet test tests/AiOps.Mcp.Tests          # hızlı, mock'lu; her değişiklikten sonra koş
dotnet run --project src/AiOps.Mcp          # lokalde stdio modda başlatır
dotnet run --project src/AiOps.Mcp -- --http # HTTP transport ile başlatır
bash deploy/linux/tests/run-tests.sh                    # Linux rolü; Git Bash'te de koşar (stub'larla)
bash deploy/linux/tests/run-installer-sandbox-tests.sh  # kurulum/kaldırma scriptleri, root gerekmez
```

`run-installer-tests.sh` hesap ve sshd ayarı değiştirir; yalnızca atılabilir makinede (CI runner) koşar.

**NuGet denetimi:** `NU1901`–`NU1904` (yayımlanmış zafiyet) yalnızca `CI=true` iken hatadır, başka yerde uyarıdır; çünkü danışma kaydı repo değişmeden de çıkar ve temiz klonun yeni ortamda derlenmesini durdurur (iki kez oldu). Düzeltmesi üst paketi yükseltmektir; geçici pin bayatlayınca NU1605 verir. Ayrıntı `Directory.Build.props`'ta.

Lab entegrasyon testleri (`AiOps.Mcp.LabTests`) gerçek sunucu ister; kendiliğinden çalıştırma, ben istediğimde çalıştırılır.

Depo public'tir: gerçek sunucu/domain adı, IP, bağlantı dizesi veya ortam config'i commit edilmez. Örneklerde `contoso.local` ve `<yer tutucu>` kullanılır; `appsettings.Production.json` ve `.claude/` `.gitignore`'dadır.

## Güvenlik değişmezleri (asla ihlal etme)

1. **Güvenlik sınırı hedeftedir (Windows'ta JEA, Linux'ta `aiops-reader`), MCP kodu değil.** MCP tarafında komut metnini string/regex ile filtreleyip "güvenli" sayan hiçbir mekanizma yazma (`StartsWith("Get-")` vb. yasak). `run_readonly` komutu olduğu gibi JEA endpoint'ine gönderir; neyin çalışabileceğine `AIOpsReader.psrc` karar verir.
2. JEA yapılandırması: `SessionType = RestrictedRemoteServer`, `LanguageMode = NoLanguage`, `TranscriptDirectory` zorunlu. `VisibleCmdlets` listesine yazma/değiştirme yapabilen hiçbir cmdlet ekleme (`Set-*`, `New-*`, `Remove-*`, `Invoke-Expression`, `Start-Process` yasak). Listeye ekleme önerin varsa yapmadan önce bana sor — bu, otonom ilerleme kuralının istisnasıdır.
   **Her girdi parametre izin listesi taşır.** Çıplak string bir girdi o cmdlet'in *tüm* parametrelerine izin verir; rol bu yüzden bir dönem keyfi registry okumasına (`-Path` ile Winlogon, servis `ImagePath`, SNMP community), ham Security log dökümüne (`-LogName`) ve başka hosta yönlenmeye (`-ComputerName`, `-CimSession`) açıktı. İzin listesine parametre eklemek de ekleme sayılır: önce bana sor. `-Path` desenini genişletmek özellikle hassastır, çünkü sanal hesap yerel yöneticidir ve registry kimlik bilgisi barındırır.
   **Linux'ta aynı kural `deploy/linux/aiops-reader` için geçerlidir:** yeni işlem, yeni anahtar ya da genişletilen değer deseni eklemeden önce bana sor. Rol sudo kullanmaz, dosya yazmaz; süreç argümanlarını (`cmdline`) ve ortam değişkenlerini okumaz.
3. Koda, config'e veya test dosyalarına credential/secret yazılmaz. Bağlantılar gMSA/entegre kimlikle kurulur. **Onaylı istisna:** Zabbix ve Grafana yalnızca API token'ı kabul eder; token `Set-AiOpsSecret.ps1` ile DPAPI şifreli, ACL'li dosyada durur, config yalnızca dosya yolunu taşır. Token loglanmaz, hata metninde maskelenir. Token'ın yetkisini Zabbix/Grafana'daki salt-okur hesap sınırlar.
4. Tool çıktılarına ham PII sızdırma eğilimini sınırla: event mesajları kırpılır, `max_events`/`max_rows` üst sınırları zorunludur ve kaldırılamaz.
5. **Grafana'da yalnızca panelde kayıtlı sorgular çalışır.** Viewer token'ı `/api/ds/query` üzerinden veri kaynağında istediği sorguyu çalıştırabilir; bu yüzden çağırandan ham sorgu alan bir parametre ekleme. Değişken değerleri `GrafanaInterpolator` içinde tek yerden doğrulanır.

## Performans kuralları

- **Filtre her zaman hedef sunucuda çalışır.** `get_events` = `Get-WinEvent -FilterXml` (asla tüm log çekip client'ta `Where-Object`). FilterXml üretimi `Tools/GetEvents` içinde tek yerden yapılır.
- PSSession havuzu: sunucu başına en fazla 1 kalıcı oturum, LRU ile en fazla 100 oturum açık tutulur, kopan oturum bir sonraki çağrıda şeffaf yenilenir.
- Çoklu sunucu çağrıları runspace pool ile paraleldir; varsayılan eşzamanlılık 20, sunucu başına timeout 30 sn, timeout'a takılan sunucu sonucu `unreachable` olarak döner (tüm çağrıyı düşürmez).
- LLM context'i korunur: `get_events` varsayılan `max_events=200`, mesaj gövdesi 500 karaktere kırpılır; `get_counters` özet istatistik (min/max/avg/son) döner, ham örnekler yalnızca istenirse.

## Bilinen tuzaklar

- **`Win32_Product` sınıfı yasaktır** (sorgu MSI reconfigure tetikler). Kurulu programlar registry `Uninstall` anahtarlarından okunur (HKLM 64-bit + WOW6432Node).
- Türkçe locale'li sunucularda performans sayacı adları farklıdır. Sayaç çözümlemesi ada değil **PDH counter index'ine** göre yapılır; İngilizce ad ↔ index eşleme tablosu `Remoting/CounterCatalog.cs`'te tutulur.
- Filo çoğunlukla Windows PowerShell 5.1; JEA ve uzak komutlar 5.1 uyumlu olmalı (PS7-özgü sözdizimi uzak tarafa gönderilmez). MCP sunucusunun kendi kodu .NET 10'dur, karışmaz.
- WinRM kotaları (`MaxConcurrentOperationsPerUser`, `MaxMemoryPerShellMB`) varsayılanda düşüktür; fan-out eşzamanlılığı bu kotaları aşacak şekilde artırılmaz.
- Dinlenen portlar `Get-NetTCPConnection -State Listen` + owning process eşleşmesiyle alınır, `netstat` parse edilmez.
- **JEA parametre izin listesi üç tuzak taşır.** (a) Kısıtlı girdi proxy fonksiyon olarak yayımlanır ve **yalnızca modül nitelikli** adla görünür; çıplak ad kaybolur, kod nitelikli göndermezse tüm filoda "is not recognized" alır. (b) Proxy ancak modül oturumda yüklüyse üretilebilir; `NetTCPIP`, `ScheduledTasks` ve `CimCmdlets` `RestrictedRemoteServer` oturumuna gelmez, bu yüzden `ModulesToImport` şart — yoksa girdi sessizce hiçbir komut üretmez. (c) `ErrorAction` ortak parametredir; izin listesine yazılırsa "defined multiple times" hatasıyla **rolün tamamı** yüklenmez.
- **SCOM zaman damgaları UTC'dir ama `Kind=Unspecified` gelir.** Örtük `DateTime`→`DateTimeOffset` dönüşümü bunları yerel sayıp host offsetini yapıştırır; sunucu tarafı pencere `[datetime]::UtcNow` ile kurulduğu için iki taraf farklı çerçevede kalır. `ScomTools.ToOffset` ve `ParseOffset` bunu tek yerden UTC'ye sabitler; psrc tarafında her damga `[datetime]::SpecifyKind(...,'Utc').ToString('o')` ile yazılır.
- **`WithTools(liste)` sessizce hiçbir tool kaydetmez:** `List<Type>` verilirse SDK'nın generic `WithTools<T>(T)` aşırı yüklemesi seçilir, derlenir ve boş kalır. `ToolCatalog.WithConfiguredTools` kullanılır; kayıt testle korunur.
- **Log satırı sahteciliği:** çağıranın metni satır sonu taşıyabilir. `SingleEntryFormatter` ilk satır dışındakileri girintiler; yeni sink eklenirse bu biçimleyiciyi kullanmalı.
- **Linux rolü (`aiops-reader`):** (a) `journalctl` `--quiet` olmadan çalışır (yetki eksikliği görünsün) ve `--lines` olmadan (filtre rolün kendi kayıtlarını elediği için yalnız o sayabilir). (b) Geçici (transient) systemd biriminin açıklaması komut satırının kendisidir, parola içerebilir; asla yazdırılmaz. (c) `df` erişemediği mount'u sessizce atlar, `--local` yeni sürümlerde OCFS2/VxFS'yi gizler; mount noktaları adıyla verilir. (d) `sshd_config` yerinde yazılmaz, rename ile değiştirilir; `.k5login` ancak zorunlu komut etkinken yazılır. (e) systemd kullanıcı yöneticisi son istekten sonra saniyelerce yaşar, `userdel` bu sürede 8 döner.
- **Hedeften gelen satırlarda regex doğrusal olmalı** (gerekirse `RegexOptions.NonBacktracking`): ayrıştırıcıları koruyan bir timeout yoktur, tek kötü niyetli sunucu çekirdeği kilitleyebilir.
- **Windows `ssh.exe` anahtar dosyası ACL'i:** sahip veya okuyan servis hesabı, SYSTEM ve Administrators dışındaysa anahtar sessizce yok sayılır. Anahtar `New-AiOpsSshKey.ps1` ile üretilir.
- **Zabbix:** 7.0'dan itibaren bilinmeyen `output` alanı hata verir, `hostgroup.get` istenmeyen `groupid`'yi düşürür (kullanılan her id açıkça istenir). `lastvalue "0"` + `lastclock "0"` "değer yok" demektir. Trend satırları iki saate kadar gecikir. Hata metinleri item key'i parametreleriyle tekrarlar, bu yüzden yalnız `ZabbixJson.TextWithKeys` üzerinden döner. Yeni `ZabbixMethod`, roldeki izin listesine ve `deploy/README.md` §11'e de eklenir.
- **Grafana:** kural ucundaki değer eşik sonucudur (1), ölçülen değer Alertmanager `__values__` ek açıklamasındadır. Veri yokken `{"results":{}}` dönebilir; bu hata değil `nodata`'dır.
- MS SQL tarafında Türkçe collation tuzağı: instance collation'ına güvenme, envanter DB'si açıkça `SQL_Latin1_General_CP1_CI_AS` ile oluşturulur (Türkçe 'I/ı' büyük-küçük dönüşümü sunucu adı/servis adı karşılaştırmalarını kırar). String karşılaştırmaları DB collation'ına bırakılır, kodda `ToUpper`/`ToLower` ile normalizasyon yapılacaksa `ToUpperInvariant` kullanılır.

## Tool sözleşmeleri (imzalar sabit, davranış Contracts'ta)

- `resolve_servers(filter)` — AD'den OU/isim desenine göre sunucu listesi
- `get_events(servers[], channel, event_ids?, level?, start, end, xpath?, max_events=200)`
- `get_counters(servers[], counter_paths[], samples=5, interval=1, include_samples=false, max_series=50)` — bir wildcard yol örnek başına bir seri açar; tavan 200, ham örnek istenirse 25
- `get_inventory(server, sections[])` — sections: services|software|ports|gpo|hotfix|certs|tasks
- `search_inventory(query)` — Qdrant üzerinden filo genelinde anlamsal arama
- `run_readonly(server, command, parameters)` — JEA endpoint'inde çalışır. Cmdlet adı **modül nitelikli** olmalı (`Microsoft.PowerShell.Management\Get-Service`): parametre kısıtı taşıyan bir JEA girdisi yalnızca nitelikli adla yayımlanır, çıplak ad bulunamaz
- `get_scom_alerts(severity?, resolution_state=0, monitoring_object?, max_alerts=100)` — açık alarmlar
- `get_scom_health(object_name, max_objects=100)` — izlenen nesnelerin sağlık durumu (DC'ler dahil)
- `get_scom_performance(object_name, counter?, hours=24, max_series=100, include_samples=false)` — SCOM'un topladığı geçmiş sayaçlar, min/avg/max/last özetli (DC'ler ve AD'ye özgü sayaçlar dahil)
- `get_scom_inventory(computer_name, max_computers=50)` — keşif verisi: DNS/IP/OU/forest/VM/OS, diskler, NIC'ler, DC'lerde FSMO rolleri
- `get_scom_alert_detail(alert_id)` — alarmın kök neden zinciri: monitor/rule, hedef sınıf, management pack, knowledge article, yürürlükteki override'lar, çözüm geçmişi
- `get_scom_state_changes(object_name, hours=24, only_unhealthy=false, max_changes=100)` — monitor sağlık geçiş zaman çizelgesi
- `get_scom_monitoring_health()` — izleme sisteminin kendi sağlığı: grey ajanlar, heartbeat, bakım modu, yönetim sunucuları, saklama süreleri, ajansız keşfedilen bilgisayarlar

- `get_linux_servers(filter?)` — `Linux:Servers` listesi (aynı zamanda izin listesi)
- `get_linux_logs(servers[], start, end, unit?, priority?, text?, max_lines=200)` — systemd journal; tavan 1000, mesaj 500 karakter
- `get_linux_metrics(servers[])` — CPU, bellek, dosya sistemi, en yoğun süreçler, başarısız birimler
- `get_linux_inventory(server, sections[], name_contains?)` — sections: os|services|software|ports|disks|network|timers; bölüm başına 500 satır
- `get_zabbix_problems(host?, host_group?, min_severity=0, include_acknowledged=true, include_suppressed=false, hours?, max_problems=100)` — tavan 200
- `get_zabbix_problem_detail(event_id)` — ifade, bağımlılıklar, item'lar, operatör güncellemeleri
- `get_zabbix_hosts(name?, host_group?, only_unavailable=false, max_hosts=100)` — tavan 200
- `get_zabbix_metrics(host, item?, hours=24, max_series=50, include_samples=false)` — min/avg/max/last; tavan 100, örnekle 10; en çok 720 saat
- `get_grafana_alerts(state?, name?, max_alerts=100)` — tavan 200; boş liste ancak `notes` da boşsa "sorun yok" demektir
- `search_grafana_dashboards(query?, tag?, max_results=50)` — tavan 200
- `get_grafana_dashboard(uid)` — değişkenler ve paneller
- `get_grafana_panel_data(dashboard_uid, panel_id, hours=1, start?, end?, variables?, max_series=50, include_samples=false)` — panelin kayıtlı sorguları; tavan 200, örnekle 25

SCOM tool'larının tamamı yönetim sunucusundaki `AIOpsScomReader` JEA ucundan, gMSA'nın SCOM
Read-Only Operator rolüyle okunur. Filo JEA ucunun erişemediği hostlar (DC'ler) yalnız buradan okunur.

**Read-Only Operator yönetim verisini okuyamaz.** `Get-SCOMAgent`, `Get-SCOMManagementServer`, heartbeat/grooming ayarları, pending ajanlar ve bildirim abonelikleri SCOM Administrator ister. `get_scom_monitoring_health` önce `$mg.IsUserAdministrator()` ile rolü sorar ve yönetici değilse bu komutları **hiç çağırmaz** (her reddedilen yönetici çağrısı yönetim sunucusunun Operations Manager günlüğüne 26319 hatası yazar; "dene, reddi yakala" yaklaşımı çağrı başına altı hata olayı üretiyordu). Okunamayanı `unavailable` listesinde adıyla bildirir, durumu `partial` yapar, ayarları `null` (asla 0) döndürür; ajan ve yönetim sunucusu listesi izleme sınıfı örneklerinden (ad + sağlık) gelir. SCOM wrapper'ında `-ErrorAction SilentlyContinue` ile yetki reddini yutma: sonuç `ok` + sıfırlar olur ve yalnızca SCOM admin olmayan bir hesapla test edince görünür. gMSA'ya SCOM Administrator verme.

İmza değişikliği gerekiyorsa önce `AiOps.Contracts`'ı güncelle, testleri uyarla, sonra implementasyon.

## Çalışma tarzım / beklentiler

- Otonom ilerle; her adımda onay isteme. Güvenlik değişmezlerine dokunan kararlar (madde 2'deki gibi) tek istisna.
- Açıklamaları kısa tut; uzun özet paragrafları yazma. Kod ve test konuşsun.
- Bir işi bitirince `dotnet build` + birim testleri koşmadan tamamlandı sayma.
- Yorumlar ve commit mesajları İngilizce, benimle iletişim Türkçe.

## Yol haritası (sıra önemli)

1. JEA çifti (`deploy/jea`) + MCP iskeleti + `get_events` uçtan uca
2. Session havuzu + paralel fan-out + `get_counters`
3. `get_inventory` + MS SQL şeması/upsert + gece turu
4. `search_inventory` (Qdrant + bge-m3)
5. `run_readonly` + `resolve_servers`
6. SCOM webhook entegrasyonu (ayrı servis, bu repoda sadece HTTP ucu)
7. Linux, Zabbix ve Grafana tool'ları (Kerberos ile SSH ve gerçek bir Zabbix sunucusu henüz denenmedi)
