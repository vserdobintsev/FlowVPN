# Сторонние компоненты и лицензии

Для отображения Markdown в чате используется Markdig 1.6.0 под лицензией BSD-2-Clause. В сборке её текст находится в `licenses/Markdig.txt`. [Лицензия в исходниках](Agent/Markdig.LICENSE) · [Markdig](https://github.com/xoofx/markdig/tree/1.6.0)

Начальный каталог моделей и провайдеров содержит данные models.dev под лицензией MIT. В сборке её текст находится в `licenses/models.dev.txt`. [Лицензия каталога](Agent/AgentCatalog.LICENSE)

Собственный код FlowVPN распространяется под **GNU General Public License version 3 only (GPL-3.0-only)**. Copyright © 2026 Владислав Сердобинцев. Полный текст приведён в `LICENSE` исходников и `licenses/FlowVPN.txt` сборки. Лицензии сторонних компонентов не меняются.

Движок запускается отдельным процессом. sing-box 1.14.6 распространяется под [GPL-3.0-or-later](https://github.com/SagerNet/sing-box/blob/v1.14.6/LICENSE). При поставке архива сохраняется исходный файл LICENSE; [исходники соответствующей версии](https://github.com/SagerNet/sing-box/tree/v1.14.6). Для каждого бинарного выпуска требуется полный комплект необходимых лицензий и соответствующих исходников, включая компоненты конкретной сборки и libcronet. Один URL здесь не объявляется выполнением всех обязательств распространителя.

Microsoft Windows App SDK, Windows SDK BuildTools, .NET и их зависимости сохраняют собственные условия лицензирования. Точные пакеты перечислены в `src/FlowVPN.WinUI/packages.lock.json`; лицензии доступны в метаданных каждого NuGet-пакета. Готовые сборки содержат файлы лицензий, поставляемые runtime-пакетами.

Дополнительный модуль совместимости Outline собирается из `modules/outline-transport` этого репозитория и закреплённых Go-зависимостей. Он загружается отдельно; тексты лицензий и уведомления включены в MSIX в каталог `licenses/outline-transport`. [Выпуск модуля 1.0.2](https://github.com/vserdobintsev/FlowVPN/releases/tag/outline-transport-v1.0.2) также содержит архивы исходников и лицензий. Версии компонентов и собственные условия перечислены в [уведомлениях модуля](https://github.com/vserdobintsev/FlowVPN/blob/outline-transport-v1.0.2/modules/outline-transport/THIRD-PARTY-NOTICES.md).

Источники общих правил: [RunetFreedom GeoIP](https://github.com/runetfreedom/russia-blocked-geoip), [RunetFreedom GeoSite](https://github.com/runetfreedom/russia-blocked-geosite). Сами списки загружаются приложением отдельно и не включены в архив исходников FlowVPN. До зеркалирования или распространения этих наборов нужно проверить их собственные условия и источники данных.
