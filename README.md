# LanMirror

Раздача любых файлов и папок по **HTTP** и **FTP** с компьютера на Windows: «зеркало Linux» на вашем ПК.
Интерфейс написан на WPF (.NET 8 и .NET 10) с [WPF-UI](https://github.com/lepoco/wpfui) 4.3 в стиле Fluent.

## Возможности

**Раздача**
- Файлы и папки можно добавлять в корень, в любую виртуальную папку и даже внутрь реальной папки с диска.
  Добавленное поверх реальной папки показывается рядом с её содержимым, а при совпадении имён заменяет реальный элемент.
- Виртуальные папки существуют только в программе, на диске их нет.
- Перетаскивание файлов и папок из Проводника; перемещение элементов внутри дерева мышью.
- Переименование (F2), удаление из раздачи (Del), временное отключение элемента, замена источника на диске.
- Копирование HTTP- и FTP-ссылки на любой элемент.

**HTTP-сервер** (Kestrel, права администратора не нужны)
- Страница «Index of /» в стиле зеркал Linux: сортировка по имени, дате и размеру, фильтр, «хлебные крошки», тёмная и светлая тема по настройке системы.
- Докачка и перемотка видео (`Range`), кэширование (`ETag`, `304`).
- Скачивание целой папки в ZIP «на лету», в том числе файлов больше 4 ГБ (ZIP64).
- Необязательная Basic-авторизация, режим «index.html» для простого сайта, JSON-список (`?format=json`).

**FTP-сервер** (только чтение)
- Анонимный вход, как на публичных зеркалах, или вход по логину и паролю.
- Пассивный (PASV/EPSV) и активный (PORT/EPRT) режимы; диапазон пассивных портов и внешний адрес для NAT.
- LIST, MLSD, NLST, SIZE, MDTM, REST (докачка), ABOR, имена в UTF-8.
- Защита от FTP-bounce и от выхода за пределы раздаваемых папок.

**Программа**
- Сворачивание и закрытие в трей, меню в трее (запуск и остановка, ссылка, выход).
- Автозапуск с Windows и запуск свёрнутой (а также ключ `--minimized`).
- QR-код адреса («Обзор» → «QR-код», кнопка у каждой ссылки или пункт меню в трее): навёл камеру телефона — и раздача открыта.
  Код можно сохранить в PNG и, например, распечатать. Консольная версия печатает его в терминале с ключом `--qr`.
- Два языка: английский (базовый) и русский, переключаются без перезапуска. Язык страниц сервера меняется вместе с языком программы.
- Темы: светлая, тёмная или как в Windows.
- Настройки: порты, сетевой интерфейс, имя сервера, скрытые файлы, ограничение скорости на одну загрузку и общее, максимум подключений, тайм-аут FTP, журнал в файл, правило брандмауэра, сброс.
- Панель с адресами для подключения и статистикой (подключения, загрузки, объём, скорость); журнал с фильтром.
- Проверка обновлений на GitHub (Настройки → Обновления): скачивание с проверкой SHA-256 и установка новой версии в один клик.
- Пароли хранятся зашифрованными (DPAPI). Можно запустить только одну копию программы: повторный запуск открывает окно уже работающей.

## Установка

На странице [Releases](https://github.com/alexsys87/LanMirror/releases) для каждой версии есть сборки под .NET 8 и .NET 10:

| Файл | Что это |
|---|---|
| `LanMirror-netN-win-x64.msi` | установщик: `Program Files\LanMirror-netN`, ярлыки в меню «Пуск» и на рабочем столе |
| `LanMirror-netN-win-x64-standalone.zip` | один `LanMirror.exe`, .NET устанавливать не нужно |
| `LanMirror-netN-win-x64.zip` | обычная сборка, нужны **.NET Desktop Runtime** и **ASP.NET Core Runtime** версии N |
| `SHA256SUMS.txt` | контрольные суммы файлов |

Варианты под .NET 8 и .NET 10 устанавливаются независимо друг от друга, поэтому их можно держать рядом.

Через [winget](https://learn.microsoft.com/windows/package-manager/) (MSI под .NET 10), когда пакет принят в каталог winget:

```bat
winget install alexsys87.LanMirror
```

Консольный сервер для Linux, NAS или Raspberry Pi есть в виде [Docker-образа](#docker).

### Обновления

Программа сама проверяет [последний релиз](https://github.com/alexsys87/LanMirror/releases/latest) при запуске (не чаще раза в 20 часов)
и показывает уведомление и точку на пункте «Настройки». В разделе «Настройки → Обновления» можно проверить вручную,
скачать и установить обновление, открыть список изменений, отключить автоматическую проверку или включить пред-релизы.

Скачивается тот же вариант, что запущен: копия, установленная через MSI, получает новый `.msi` и сразу запускает его,
одиночный exe получает `-standalone.zip`, обычная сборка получает `.zip`. Перед сохранением файл сверяется с SHA-256 из релиза.

## Сборка

Нужны Windows 10/11, [.NET SDK 10](https://dotnet.microsoft.com/download) (для запуска тестов под .NET 8 нужен ещё
.NET 8 Runtime) и Visual Studio 2026 или Rider (можно и без IDE). Проекты собираются сразу под `net8.0` и `net10.0`
(WPF: `net8.0-windows` и `net10.0-windows`), общая версия и свойства находятся в `Directory.Build.props`.

```bat
dotnet build LanMirror.sln -c Release
dotnet test tests\LanMirror.Core.Tests -c Release
dotnet run --project src\LanMirror -f net10.0-windows
```

Тесты (`tests/LanMirror.Core.Tests`, xUnit) запускают настоящие HTTP- и FTP-серверы на свободных портах `127.0.0.1` и проверяют:
- HTTP: `Range` (части, хвост, суффикс, `416`, несколько диапазонов), `If-Range`, `ETag`/`304`, `HEAD`, листинг в JSON,
  ZIP папки и всей раздачи, **ZIP64** для файла больше 4 ГБ (разреженный файл, архив проверяется по ходу скачивания), Basic-авторизацию;
- выход за пределы раздачи: `../`, `%2e%2e`, `..%2f`, `..%5c`, обратные слеши, `%00`, абсолютные пути — и по HTTP, и по FTP;
- FTP: вход, `NLST`/`MLSD`/`LIST`, `RETR`, `REST`, `EPSV`, активный режим, запрет записи и **FTP-bounce**
  (`PORT`/`EPRT` на чужой адрес или порт ниже 1024 отклоняются);
- модуль обновлений (`GitHubUpdater`).

Один exe-файл, которому не нужен установленный .NET:

```bat
dotnet publish src\LanMirror -f net10.0-windows -p:PublishProfile=win-x64-standalone
```

Результат появится в `publish\net10.0-windows\win-x64-standalone\LanMirror.exe` (для .NET 8 укажите `-f net8.0-windows`).

Обычная (framework-dependent) сборка требует **.NET Desktop Runtime** и **ASP.NET Core Runtime** той же версии: сервер HTTP работает на Kestrel.

```bat
dotnet publish src\LanMirror -c Release -f net10.0-windows -r win-x64 --self-contained false -o publish\framework-dependent
```

### Установщик MSI

MSI собирается из одиночного exe с помощью [WiX Toolset](https://wixtoolset.org/) 5:

```powershell
dotnet tool install --global wix --version 5.0.2
wix extension add --global WixToolset.UI.wixext/5.0.2
./installer/Build-Msi.ps1 -PublishDirectory publish/net10.0-windows/win-x64-standalone -DotNetMajor 10 -ProductVersion 1.0.0
```

Установщик появится в `artifacts\LanMirror-net10-win-x64.msi`. `installer/Test-Msi.ps1` устанавливает его в папку с пробелами,
проверяет файлы, ярлыки и запись реестра, а затем удаляет (нужны права администратора).

### GitHub Actions и релизы

- `build.yml` — на каждый push в `main` и pull request: сборка WPF под .NET 8 и .NET 10, тесты, обычная сборка,
  одиночный exe и MSI (с проверкой установки и удаления), проверка скрипта подписи одноразовым сертификатом
  и манифестов winget. Всё это можно скачать в артефактах запуска.
- `release.yml` — на тег `v*`: версия программы берётся из тега, собираются, подписываются и проверяются файлы для обоих .NET,
  считаются `SHA256SUMS.txt` и создаётся релиз GitHub. Тег с суффиксом (`v1.2.0-beta.1`) публикуется как пред-релиз.
  Для окончательного релиза создаются манифесты winget.
- `docker.yml` — собирает и проверяет Docker-образ (linux/amd64 и linux/arm64), а на тег `v*` публикует его в GitHub Container Registry.

```bash
git tag v1.2.0
git push origin v1.2.0
```

### Подпись кода

Без цифровой подписи Windows SmartScreen показывает «Windows защитила ваш компьютер» при запуске скачанного exe и MSI.
`release.yml` подписывает `LanMirror.exe`, `LanMirror.dll`, `LanMirror.Core.dll` и MSI (`installer/Sign-Files.ps1`, signtool с меткой времени),
если в **Settings → Secrets and variables → Actions** заданы секреты одного из способов. Без них релиз собирается неподписанным.

**Azure Artifact Signing** (бывший Trusted Signing, рекомендуется: сертификат выпускает и хранит Microsoft, около $10 в месяц):

| Секрет | Значение |
|---|---|
| `SIGNING_ENDPOINT` | адрес региона учётной записи, например `https://weu.codesigning.azure.net` |
| `SIGNING_ACCOUNT` | имя учётной записи Artifact Signing |
| `SIGNING_PROFILE` | имя профиля сертификата |
| `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, `AZURE_CLIENT_SECRET` | регистрация приложения в Entra ID с ролью *Artifact Signing Certificate Profile Signer* |

**Файл сертификата** (`.pfx`): `SIGNING_PFX_BASE64` (файл в Base64) и `SIGNING_PFX_PASSWORD`.
С 2023 года сертификаты для подписи кода выдаются только на токене или в облачном HSM, поэтому этот способ подходит
для уже имеющегося экспортируемого сертификата.

Переменная `SIGNING_REQUIRED` = `true` (вкладка *Variables*) запрещает выпускать релиз без подписи.
Подпись убирает предупреждение «неизвестный издатель», а репутация SmartScreen набирается по мере скачиваний.

### winget

Для окончательного релиза `release.yml` создаёт манифесты (`packaging/winget/New-WingetManifests.ps1`) и кладёт их в артефакт `winget-manifests`.
Если задан секрет `WINGET_TOKEN` (classic personal access token с правом `public_repo`), они сразу отправляются
pull request в [microsoft/winget-pkgs](https://github.com/microsoft/winget-pkgs) через `wingetcreate`.
Первую версию модераторы winget проверяют вручную, последующие обычно принимаются автоматически.

## Использование

1. Откройте «Раздача» и перетащите файлы или папки (или нажмите «Добавить файлы» / «Добавить папку»).
   Чтобы положить элемент в конкретную папку, выделите её или перетащите прямо на неё.
2. На «Обзоре» нажмите «Запустить» (по умолчанию серверы запускаются сами).
3. Откройте на другом устройстве адрес `http://<IP>:8080/` или подключитесь FTP-клиентом к `ftp://<IP>:2121/`.

> Современные браузеры (Chrome, Edge, Firefox) больше не открывают `ftp://`.
> Для FTP подойдут Проводник Windows (кнопка рядом с адресом на «Обзоре»), FileZilla, Total Commander, WinSCP или `wget`/`curl`.
> Для просмотра из браузера используйте HTTP: страница выглядит так же, как каталоги на зеркалах дистрибутивов.

При первом запуске Windows может спросить разрешение для брандмауэра. Если вы его пропустили, используйте кнопку «Настройки → Брандмауэр Windows → Добавить правило».

**Переносной режим:** положите пустой файл `portable` рядом с `LanMirror.exe`, и настройки будут храниться в папке `data` рядом с программой, а не в `%AppData%\LanMirror`.

## Консольная версия

`src/LanMirror.Cli` — тот же сервер без окна, работает на Windows, Linux и macOS:

```bash
dotnet run --project src/LanMirror.Cli -f net10.0 -- --http 8080 --ftp 2121 --lang ru  D:\ISO  "Дистрибутивы/Linux=D:\Linux"
```

Путь в виде `виртуальная/папка=C:\путь` кладёт элемент в виртуальную папку.
Другие ключи: `--user u --password p`, `--limit KBps`, `--total-limit KBps`, `--pasv 50000-50100`, `--pasv-address host`,
`--bind 192.168.1.10`, `--name LanMirror`, `--hidden`, `--no-ftp`, `--no-http`, `--qr` (QR-код первого адреса в терминале).
Без путей раздаётся текущая папка.

### Docker

Образ `ghcr.io/alexsys87/lanmirror` (linux/amd64 и linux/arm64) раздаёт смонтированную папку `/data`.
Проще всего запустить его в сети хоста (Linux): тогда работают и HTTP, и все режимы FTP:

```bash
docker run -d --name lanmirror --restart unless-stopped --network host -v /srv/iso:/data:ro ghcr.io/alexsys87/lanmirror
```

С пробросом портов (Docker Desktop, NAS):

```bash
docker run -d --name lanmirror --restart unless-stopped -p 8080:8080 -p 2121:2121 -p 50000-50100:50000-50100 -v /srv/iso:/data:ro ghcr.io/alexsys87/lanmirror
```

Через проброс портов FTP-клиенты должны использовать `EPSV` (curl, wget, FileZilla делают это сами): в ответе на `PASV` сервер
сообщает внутренний адрес контейнера. Аргументы после имени образа заменяют `/data`: можно передать ключи и несколько путей,
например `--password secret /data`. Папка `/data` видна по адресу `http://<IP>:8080/data/`. Сервер работает не от root;
каталоги должны быть доступны на чтение всем (`chmod -R a+rX`).
Образ появляется после первого тега `v*`; чтобы скачивать его без входа в GitHub, сделайте пакет публичным
(страница пакета → *Package settings* → *Change visibility*).

Собрать образ самостоятельно:

```bash
docker build -t lanmirror .
```

## Структура

```
src/
  LanMirror.Core/   серверная часть без UI (net8.0 и net10.0, кроссплатформенная)
    Vfs/            виртуальная файловая система: виртуальные папки + реальные файлы и папки
    Http/           HTTP-сервер (Kestrel), страница каталога, ZIP, Range
    Ftp/            FTP-сервер
    Services/       ServerHost (запуск и остановка, настройки на лету), ограничение скорости, статистика
    Updates/        проверка и скачивание релизов GitHub (общий с FlashTool GitHubUpdater)
  LanMirror/        WPF-приложение (net8.0-windows и net10.0-windows, WPF-UI)
    Views/          главное окно и страницы: Обзор, Раздача, Журнал, Настройки
    ViewModels/     MVVM
    Services/       конфигурация, трей, автозапуск, темы, брандмауэр, одна копия программы, обновления
    Localization/   Strings.en.xaml (базовый) и Strings.ru.xaml
  LanMirror.Cli/    консольный хост
tests/
  LanMirror.Core.Tests/  тесты (xUnit): HTTP- и FTP-сервер, ZIP64, выход за пределы раздачи, обновления
installer/          сборка и проверка MSI (WiX), подпись кода
packaging/winget/   генератор манифестов winget
Dockerfile          образ консольного сервера
.github/workflows/  build.yml (CI), release.yml (релизы по тегу), docker.yml (Docker-образ)
```

Чтобы добавить ещё один язык, скопируйте `Strings.ru.xaml` в `Strings.<код>.xaml`, переведите строки и добавьте язык в `Loc.Supported` и в список на странице настроек. Непереведённые строки подставятся из английского.

## Лицензия

[MIT](LICENSE). Используются [WPF-UI](https://github.com/lepoco/wpfui) (MIT) и [QRCoder](https://www.nuget.org/packages/QRCoder) (MIT).
