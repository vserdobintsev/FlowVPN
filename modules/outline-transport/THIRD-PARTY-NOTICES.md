# Сторонние компоненты транспорта Outline

Бинарник собирается из исходников этого репозитория и закреплённых Go-модулей. Код адаптера распространяется под GPL-3.0-only; сторонние компоненты сохраняют собственные лицензии и уведомления. Исходники зависимостей не изменены.

| Компонент | Версия | Лицензия и текст |
| --- | --- | --- |
| [Outline SDK](https://github.com/OutlineFoundation/outline-sdk/tree/v0.1.0) | v0.1.0 | [Apache-2.0](licenses/outline-sdk.txt), Copyright The Outline Authors |
| [go-shadowsocks2](https://github.com/shadowsocks/go-shadowsocks2/tree/v0.1.5) | v0.1.5 | [Apache-2.0](licenses/go-shadowsocks2.txt) |
| [golang.org/x/crypto](https://cs.opensource.google/go/x/crypto/+/refs/tags/v0.59.0:) | v0.59.0 | [BSD-3-Clause](licenses/go-x-crypto.txt), Copyright 2009 The Go Authors |
| [golang.org/x/sys](https://cs.opensource.google/go/x/sys/+/refs/tags/v0.50.0:) | v0.50.0 | [BSD-3-Clause](licenses/go-x-sys.txt), Copyright 2009 The Go Authors |
| [Go runtime и стандартная библиотека](https://github.com/golang/go/tree/go1.27.4) | go1.27.4 | [BSD-3-Clause](licenses/go.txt), Copyright 2009 The Go Authors |

Точные контрольные суммы модулей находятся в `go.sum`, версия и контрольная сумма toolchain — в `toolchain.lock.json`. `go version -m flowvpn-outline-transport.exe` показывает версии компонентов конкретной сборки. Тестовые зависимости из `go.sum` не означают, что все их пакеты попали в бинарник.

Уведомления относятся к Outline Transport 1.0.2. Архив исходников содержит также закреплённые зависимости, необходимые для тестов и автономной сборки.
