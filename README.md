# NOX VPN для Windows

Клиент для Windows 10/11 x64. Написан на C# и WPF, работает на Hiddify, Xray и sing-box.

## Как пользоваться

Распаковать архив целиком и открыть `NoxVpn.exe`. Приложение запросит права
администратора — они нужны для TUN. Отдельно устанавливать .NET не нужно.

В разделе «Профиль» указать адрес API и никнейм либо импортировать свою
VLESS, Trojan или Shadowsocks ссылку из буфера обмена.
Затем выбрать сервер и подключиться.

Крестик прячет окно в трей, соединение остаётся активным.
Для полного закрытия выбрать «Выход» в трее или боковой панели.

## Настройки

- Четыре темы: системная, светлая, тёмная и полночь.
- Выбор ядра, DNS, MTU и резервного подключения. В автоматическом режиме первым идёт Hiddify.
- Исключения приложений из VPN по полному пути к EXE.
- Проверка обновлений при запуске и вручную.

После изменения параметров сети или исключений нужно сохранить настройки
и переподключиться. Дочерние EXE добавляются в исключения отдельно.
DNS-запросы могут выполняться общим процессом Windows, а не самим приложением.

Kill switch пока нет: после отключения VPN работает обычный интернет.
Никнейм в API — не пароль; зная его, можно получить конфиги профиля.

## Обновления

Репозиторий по умолчанию — `Classik1/NoxVpnWindows`.
Новая версия устанавливается из настроек после отключения VPN.
Проверяются SHA-256 архива и версия; старая папка остаётся рядом как `.backup-*`.
Профили хранятся отдельно и при обновлении сохраняются.
EXE пока без подписи издателя.

## Сборка

Нужны Windows, .NET SDK 10 и Python 3.

```powershell
python tools/fetch_native.py
dotnet build Nox.Desktop.slnx -c Release
dotnet run --project tests/Nox.Tests -c Release -- --native-check
powershell -ExecutionPolicy Bypass -File tools/package-release.ps1
```

Готовая папка: `artifacts/publish/win-x64-<версия>/`.
Архив и SHA-256: `artifacts/releases/<версия>/`.
Версия задаётся в `Directory.Build.props`.
Ядра скачиваются с проверкой хешей из `native/hashes.json`.

Для публикации через GitHub CLI:

```powershell
powershell -ExecutionPolicy Bypass -File tools/package-release.ps1 -Publish -Repository Classik1/NoxVpnWindows
```

Использовать вместо обычной упаковки: готовый ZIP скрипт повторно не перезаписывает.
Обновлятор ищет `nox-windows-x64.zip` в стабильном релизе с тегом
`windows-vMAJOR.MINOR.PATCH` или `vMAJOR.MINOR.PATCH`.

## Данные и тесты

Профили и настройки зашифрованы DPAPI и находятся в
`%LOCALAPPDATA%\NOX VPN\profiles.dpapi`. Они привязаны к учётной записи Windows.
Если UAC запрашивает другого пользователя, у него будет отдельное хранилище.

Тесты находятся в `tests/Nox.Tests`. `--native-check` проверяет конфиги настоящими
ядрами без подключения VPN. `--no-ui` пропускает отрисовку, `--pointer-ui`
проверяет мышь в тестовом окне и временно перемещает курсор.

## Структура

- `src/Nox.Domain` — модели и разбор ссылок.
- `src/Nox.Infrastructure` — API, хранение, процессы и обновления.
- `src/Nox.Desktop` — интерфейс.
- `tools` — загрузка ядер и упаковка.

## Сторонние компоненты

- [Hiddify Core 6.0.0](https://github.com/hiddify/hiddify-core/tree/v6.0.0)
- [Xray 26.11.9](https://github.com/XTLS/Xray-core/tree/v26.11.9), MPL-2.0
- [sing-box 1.14.9](https://github.com/SagerNet/sing-box/tree/v1.14.9), GPL-3.0
- [Wintun 0.14.1](https://www.wintun.net/)
- [Manrope](https://github.com/google/fonts/tree/main/ofl/manrope), SIL OFL

Лицензии входят в дистрибутив. У Hiddify есть дополнительные условия, включая
NonCommercial; полный текст — `native/licenses/Hiddify-LICENSE.txt` в сборке.
При распространении нужно соблюдать лицензии компонентов и требования
к предоставлению исходников.
