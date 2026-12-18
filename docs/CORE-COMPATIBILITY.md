# Совместимость ядер

Поддерживаются ссылки VLESS, Trojan и Shadowsocks.
Совместимость зависит от транспорта и параметров ссылки, а не от версии панели.

- Xray: TCP/RAW, WS, gRPC, HTTPUpgrade, XHTTP, VLESS Encryption.
- Hiddify: ссылка разбирается его конвертером; параметры encryption и flow проверяются.
- sing-box: используется для совместимых транспортов и как TUN-адаптер Xray.
- gRPC authority/multiMode и Reality pqv направляются в Xray.
- XHTTP и VLESS Encryption не переключаются на обычный sing-box.

Произвольный JSON, VMess, Hysteria2, TUIC, Mieru, SS-плагины и подписки
в Windows-клиенте пока не поддерживаются.

Из результата конвертера Hiddify берётся один outbound. Входящие соединения,
маршруты и API из импортированного конфига не используются: клиент создаёт свои.

Тесты проверяют конфиги через `xray -test`, `sing-box check` и Hiddify `parse`.
Это проверка формата, не проверка подключения к серверу.

## Ссылки

- [Формат ссылок 3x-ui](https://github.com/MHSanaei/3x-ui/blob/v3.12.0/docs/content/docs/ru/config/share-links.mdx)
- [Конвертер Hiddify](https://github.com/hiddify/hiddify-core/blob/v6.0.0/cmd/cmd_config_parse.go)
- [Запуск Hiddify](https://github.com/hiddify/hiddify-core/blob/v6.0.0/cmd/cmd_sing_run.go)
