# MasterSCADA 4D MCP

MCP-сервер, через который ИИ-ассистент (Claude Code, Codex или другой MCP-клиент) работает с проектом, открытым в редакторе **MasterSCADA 4D**: создаёт и правит окна, привязывает элементы к тегам, копирует объекты вместе со связями, пишет ST-программы, ищет ошибки в проекте.

*An MCP server that lets AI assistants edit projects open in the MasterSCADA 4D (1.3.8) editor: screens, bindings, objects, ST code, project audit. Documentation is in Russian.*

> Независимый проект, не связан с ООО «МПС софт» и не поддерживается им. MasterSCADA — товарный знак правообладателя. Нужна своя установленная MasterSCADA 4D: её библиотеки в репозиторий не входят.

## Что можно попросить

- «Покажи окна проекта и что к чему привязано на главном экране»
- «Добавь на экран вентиляции кнопку «Пуск» и привяжи её к команде П5»
- «Сделай установку П38 копией П10 с Modbus-адресом 122 и проверь, что связи перенеслись»
- «Замени во всех окнах “Приточка” на “Приточная установка”, сначала покажи совпадения»
- «Проверь проект: каналы без связей, пустые сообщения, окна, из которых нет выхода»

Ассистент сам выбирает инструменты. Изменения сразу видны в редакторе, каждый пакет правок отменяется обычным Undo, на диск они попадают только после сохранения.

## Как это устроено

```
MCP-клиент  ──stdio──►  сервер (Node.js, src/)  ──named pipe──►  расширение MasterScadaMcp.dll (bridge/)
                                                                 внутри редактора MasterSCADA 4D
```

Расширение работает в самом редакторе и пользуется его API, поэтому файлы проекта в обход редактора не меняются.

## Требования

| | |
|---|---|
| ОС | Windows |
| MasterSCADA 4D | **1.3.8.25788**: на других версиях не проверялось, расширение нужно собирать под свою |
| Node.js | 22.13 или новее |
| .NET SDK | 6.0, только для сборки из исходников |
| Права | администратор, только для установки расширения |

## Установка

**1. Скачайте программу.** Есть два варианта.

*Готовый архив* — для MasterSCADA 4D 1.3.8.25788, расширение уже собрано. Скачайте `MasterSCADA-MCP-<версия>.zip` со страницы [Releases](https://github.com/Goblin202/masterscada-ai/releases/latest) и распакуйте в `C:\`, получится папка `C:\MasterSCADA-MCP`.

*Из исходников* — для другой сборки MasterSCADA или если хотите собрать сами. Нужен .NET SDK 6.

```powershell
git clone https://github.com/Goblin202/masterscada-ai.git C:\MasterSCADA-MCP
cd C:\MasterSCADA-MCP
npm run build:bridge
```

Если MasterSCADA стоит не в `C:\Program Files\MPSSoft\MasterSCADA 4D 1.3\bin`, укажите путь, как описано в [docs/development.md](docs/development.md#сборка-расширения).

**2. Поставьте зависимости сервера** (нужен интернет).

```powershell
cd C:\MasterSCADA-MCP
npm ci
```

**3. Установите расширение.** Закройте MasterSCADA и выполните в PowerShell **от имени администратора**:

```powershell
powershell -ExecutionPolicy Bypass -File C:\MasterSCADA-MCP\bridge\install.ps1
```

Для другой папки MasterSCADA добавьте `-MasterScadaBin "<путь к bin>"`. Прежняя версия DLL сохраняется рядом как `.bak-<дата>`.

**4. Подключите сервер к MCP-клиенту.**

Claude Code:

```powershell
claude mcp add --scope user masterscada4d -- node C:\MasterSCADA-MCP\src\server.mjs
```

Codex, файл `~/.codex/config.toml`:

```toml
[mcp_servers.masterscada4d]
command = "node"
args = ['C:\MasterSCADA-MCP\src\server.mjs']
tool_timeout_sec = 120
```

Клиенты с настройкой в JSON:

```json
{
  "mcpServers": {
    "masterscada4d": {
      "command": "node",
      "args": ["C:\\MasterSCADA-MCP\\src\\server.mjs"]
    }
  }
}
```

**5. Проверьте.** Откройте проект в MasterSCADA, начните новую сессию в клиенте и попросите: «Покажи открытый проект MasterSCADA и список окон».

Первые правки делайте на копии проекта.

### Обновление и удаление

Обновление: закройте редактор, распакуйте новый архив поверх старой папки (или выполните `git pull` и `npm run build:bridge`), затем `npm ci` и `install.ps1`. После этого начните новую сессию в клиенте. Обновлять нужно обе части, сервер и расширение.

Удаление: закройте редактор, удалите `MasterScadaMcp.dll` из `bin\Addins` MasterSCADA и уберите сервер из настроек клиента.

## Инструменты

| Группа | Инструменты |
|---|---|
| Поиск и чтение | `editor_status`, `editor_find`, `editor_tree`, `editor_window`, `editor_get`, `editor_links`, `editor_types` |
| Правка | `editor_edit` (пакет операций одной транзакцией), `editor_text` (поиск и замена по проекту), `editor_script` (C# внутри редактора) |
| Проверка | `editor_check`, `editor_compile` (полная компиляция), `editor_audit`, `editor_compare`, `editor_preview` |
| Проекты | `editor_project` (список, открыть, закрыть) |
| Сохранение и откат | `editor_save`, `editor_undo`, `editor_backup` |
| Прочее в редакторе | `editor_export` (выгрузка в файл), `editor_open` (показать элемент в дереве) |
| Без редактора | `project_list`, `project_elements` (снимки сборок), `project_tables`, `project_table_read`, `project_table_patch` (CSV), `opc_browse`, `opc_read` (чтение тегов по OPC UA) |

Все операции, параметры и примеры — в [справочнике](docs/reference.md). Так выглядит пакет, который ставит на окно кнопку и привязывает её к параметру программы:

```json
{"ops":[
  {"op":"place","parent":72026,"source":9822,"name":"Пуск","props":{"X":1650,"Y":180,"Width":180,"Текст":"ПУСК"}},
  {"op":"bind","id":"$0","param":"Нажата","to":"Объекты.PV.Ресурсы.Программы.PV1_1.Параметры.START","direction":"write"}
]}
```

## Безопасность

- **Пакет правок атомарен.** Если одна операция не прошла, не применяется ничего. С `dryRun: true` пакет выполняется и сразу откатывается.
- **Есть резервная копия.** Перед первым изменением за сессию проект архивируется в `%LOCALAPPDATA%\MasterSCADA-MCP\backups`.
- **Доступ только у вас.** Расширение принимает команды только от текущего пользователя Windows, по токену сессии. Если открыт другой проект, запись отклоняется.
- **Оборудованием сервер не управляет.** Инструментов для записи в работающий узел нет, OPC UA — только чтение.
- **`editor_script` выполняет произвольный код C#** с правами редактора. Не разрешайте его в клиенте без подтверждения.
- **Данные проекта уходят модели.** Всё, что прочитал ассистент, попадает к поставщику вашей ИИ-модели. Проверьте, что условия заказчика это допускают.

## Настройка

Переменные окружения сервера, все необязательные:

| Переменная | Назначение |
|---|---|
| `MASTERSCADA_MCP_BACKUP` | `0` — не делать копию перед первой записью |
| `MS4_MCP_MAX_CHARS` | предел длины ответа в символах, по умолчанию 16000 |
| `MASTERSCADA_PROJECTS` (или `MS4_PROJECTS_DIR`) | папка проектов, по умолчанию `C:\Users\Public\Documents\MasterSCADA4D1.3\Projects` |
| `MS4_PROJECT_CACHE` | папка снимков сборок для `project_list` и `project_elements` |
| `MS4_EXCHANGE` | папка CSV для `project_table_*`, по умолчанию `exchange` |
| `MS4_ENDPOINT` | адрес узла для `opc_*`: `opc.tcp://имя:порт` |
| `MS4_SECURITY` | `SignAndEncrypt` (по умолчанию) или `None` |
| `MS4_USERNAME`, `MS4_PASSWORD` | логин и пароль OPC UA, только вместе с `SignAndEncrypt` |
| `MS4_PKI` | папка сертификатов OPC UA, по умолчанию `~/.masterscada-mcp/pki` |

## Если не работает

| Признак | Что сделать |
|---|---|
| `EDITOR_NOT_RUNNING` | Запустите MasterSCADA. Если она открыта, проверьте, что `MasterScadaMcp.dll` лежит в `bin\Addins`, и перезапустите редактор |
| `NO_PROJECT`, `PROJECT_NOT_OPEN` | Откройте нужный проект в редакторе |
| `Invalid discriminator value` | Сервер старый и не знает операцию: обновите его и начните новую сессию |
| В `editor_status` есть `opsNotInServer` | Расширение новее сервера: обновите и перезапустите сервер |
| В `editor_status` есть `opsNotInBridge` | Сервер новее расширения: установите DLL той же версии |
| `install.ps1` просит закрыть редактор | Закройте все окна MasterSCADA: DLL занята, пока редактор работает |
| В клиенте не видно новых инструментов | Начните новую сессию: список берётся при подключении |

Не помогло — [создайте обращение](https://github.com/Goblin202/masterscada-ai/issues). Рабочие проекты, адреса оборудования и данные заказчика не прикладывайте: обращения видны всем.

## Документация

- [Справочник инструментов](docs/reference.md)
- [Разработка: структура, сборка, тесты](docs/development.md)
- [История версий](CHANGELOG.md)

## Лицензия

[MIT](LICENSE)
