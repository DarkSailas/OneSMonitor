# Интеграция OneSMonitor с ПО Zabbix: Руководство администратора

## 1. Архитектурный обзор

Система OneSMonitor реализует передачу метрик в Zabbix посредством протокола **Zabbix Sender** (L7-протокол поверх TCP). Взаимодействие осуществляется по инициативе OneSMonitor (Push-модель), что позволяет исключить задержки на стороне опроса Zabbix и снизить нагрузку на RAS/RAC.

### Параметры инфраструктуры
Все базовые настройки интеграции расположены в файле конфигурации `appsettings.json`:

```json
{
  "Monitoring": {
    "ZabbixReportIntervalSeconds": 30,
    "ZabbixDetailedReportIntervalSeconds": 300,
    "ZabbixThrottlingThreshold": 3,
    "ZabbixLldIntervalMinutes": 60,
    "LockExcludedDatabases": ["Productions_Synch", "Fitness_old"],
    "Zabbix": {
      "Server": "10.168.2.126",
      "Port": 10051,
      "DefaultHostName": "monitoring_1c_databases",
      "ZabbixCompressionEnabled": true
    }
  }
}
```

*   **Server**: IP-адрес или FQDN Zabbix-сервера (или Zabbix Proxy), принимающего данные.
*   **Port**: Стандартный порт Zabbix Trapper (по умолчанию `10051`).
*   **DefaultHostName**: Технический идентификатор (Host Name) узла сети в Zabbix.
*   **ZabbixCompressionEnabled**: Включить zlib-сжатие payload (ZBXD флаг `0x04`). Требуется **Zabbix 3.4+**. Снижает трафик примерно **в 7–8 раз** (~85% экономии). По умолчанию `true`. При возникновении проблем совместимости установить `false`.
*   **ZabbixThrottlingThreshold**: Количество циклов «подтверждения» статуса перед отправкой. Защищает от дребезга (flapping). Если статус базы изменился, монитор подождет N циклов стабильности нового статуса прежде чем отправить его в Zabbix.
*   **ZabbixLldIntervalMinutes**: Интервал отправки JSON-структуры для автоматического обнаружения (LLD).
*   **LockExcludedDatabases**: Массив имён баз данных на PROD-кластерах, для которых необходимо подавлять алерты о блокировке сеансов и регламентных заданий. Полезно для технических и синхронизационных баз.

---

## 2. Права доступа (RBAC)

Доступ к разделу **«Zabbix»** в веб-интерфейсе OneSMonitor (просмотр логов отправки, истории пакетов и текущей конфигурации) регулируется ролевой моделью в `appsettings.json`.

Чтобы предоставить пользователю или группе доступ к мониторингу интеграции:
1. В секции `Security.Roles` добавьте таб `zabbix` в список разрешенных:
   ```json
   "Tabs": ["overview", "servers", "zabbix"]
   ```
2. Администраторы с `AdminGroups` имеют полный доступ к разделу по умолчанию.

---

---

## 2. Управление коллекцией и алертами

Для гибкого управления нагрузкой и составом данных в корневом каталоге предусмотрен файл-дескриптор `zabbix_metrics.json`. Изменения применяются «на лету» без необходимости рестарта сервиса.

### 2.1. Конфигурация критических событий (CriticalAlerts)
Секция `CriticalAlerts` в файле `zabbix_metrics.json` управляет порогами алертов. Изменения применяются **автоматически в следующем цикле мониторинга** без перезапуска службы.

```json
  "CriticalAlerts": {
    "TrackLocks": true,
    "TrackRestarts": true,
    "PersistenceCycles": 3,
    "CpuWarningThreshold": 90.0,
    "CpuCriticalThreshold": 95.0,
    "RamWarningThreshold": 90.0,
    "RamCriticalThreshold": 95.0,
    "DiskWarningThresholdGb": 10,
    "DiskCriticalThresholdGb": 5,
    "DiskWarningThresholdPct": 85.0,
    "DiskCriticalThresholdPct": 95.0
  }
```

*   **TrackLocks**: Вкл/выкл отслеживание блокировок сессий и заданий.
*   **TrackRestarts**: Вкл/выкл детектирование перезапуска служб.
*   **Thresholds (CPU/RAM/Disk)**: Пороги для формирования алертов в UI и отправки в Zabbix.

### 2.2. Группы метрик Zabbix
Секция `Metrics` позволяет управлять составом данных. Добавлена возможность фильтрации метрик по контурам.

| Группа метрик | Поля конфигурации | Описание |
| :--- | :--- | :--- |
| **SummaryStatus** | `Enabled`, `Environments` | Агрегированные счетчики по всей инфраструктуре (всего баз, сессий и т.д.). |
| **ServiceStatus** | `Enabled`, `Environments` | Детальный мониторинг состояния Windows-служб 1С и их PID. |
| **DatabaseDetails**| `Enabled`, `Environments` | Поэкземплярный мониторинг ИБ: статус доступности, сессии, блокировки. |
| **DatabaseLocks** | `Enabled`, `Environments` | Блокировки сессий и рег.заданий. Ключи: `1c.db.sessions_lock[]`, `1c.db.jobs_lock[]`. |
| **HungSessions** | `Enabled`, `Environments` | Детектирование «зависших» сеансов (превышающих 24 часа). |
| **SystemMetrics** | `Enabled`, `Environments` | Системные ресурсы: Нагрузка CPU, Свободная RAM, **Аптайм ОС**. |
| **DiskMetrics** | `Enabled`, `Environments` | Состояние дисковой подсистемы серверов 1С (WMI). |
| **LicenceServers** | `Enabled`, `Environments` | Статусы и алерты по серверам раздачи ключей (HASP/Guardant/SentinelLM). |

### 2.3. Фильтрация по контурам (Environments)
Для каждой группы метрик можно указать список разрешенных контуров:
```json
"DatabaseDetails": {
  "Enabled": true,
  "Environments": ["PROD"],
  "Description": "Детальные счетчики по базам"
}
```
*   Если `Environments` не указан или пуст — метрики собираются для всех серверов.
*   Если указан `["PROD"]` — метрики будут отправляться только для кластеров, у которых в `appsettings.json` параметр `Environment` установлен в `PROD`.

### 2.4. Эшелонированная отправка
Для минимизации нагрузки на сеть и базу данных Zabbix внедрена двухуровневая система отправки:

1.  **Быстрый эшелон (Fast Tier)**:
    - **Интервал**: Задается параметром `ZabbixReportIntervalSeconds` (по умолчанию 30с).
    - **Состав**: Критически важные метрики — статусы служб, доступность баз, аппаратные алерты (CPU/RAM/Disk), флаги перезапуска служб.
    - **Вес пакета**: ~10-20 Кб.

2.  **Детальный эшелон (Detailed Tier)**:
    - **Интервал**: Задается параметром `ZabbixDetailedReportIntervalSeconds` (по умолчанию 300с).
    - **Состав**: Тяжелая телеметрия — счетчики сессий и соединений по каждой базе, использование памяти каждым процессом `rphost`, данные о лицензиях.
    - **Вес пакета**: До 200 Кб и выше (в зависимости от кол-ва баз и процессов).

3.  **Автообнаружение (LLD Tier)**:
    - **Интервал**: Задается параметром `ZabbixLldIntervalMinutes` (по умолчанию 60м).
    - **Состав**: JSON-структуры для Low-Level Discovery баз и служб.
    - **Назначение**: Автоматическое создание Item-ов и Trigger-ов в Zabbix без ручного вмешательства.

---

## 3. Продвинутые функции интеграции

### 3.1. Защита от дребезга (Throttling / Flapping Protection)
Для минимизации ложных срабатываний (например, кратковременный сетевой лаг при опросе RAS) внедрен механизм подтверждения статуса.
- Если статус базы изменился (например, с OK на Error), отправка в Zabbix **блокируется**. 
- Приложение начинает внутренний счетчик подтверждений. 
- Только если статус остается неизменным в течение `ZabbixThrottlingThreshold` циклов, новое состояние отправляется в Zabbix.
- Если статус вернулся в исходное состояние до истечения порога — алерт в Zabbix **не отправляется вовсе**.

### 3.2. Автоматическое обнаружение (LLD)
OneSMonitor генерирует JSON-пакеты, совместимые с Zabbix LLD:

*   **Базы 1С**: Ключ `1c.databases.discovery`. Содержит макрос `{#DBNAME}`.
*   **Службы**: Ключ `1c.services.discovery`. Содержит макросы `{#SVCNAME}` и `{#SVCHOST}`.

**Как настроить в Zabbix**:
1. Создайте **Discovery Rule** с типом `Zabbix trapper` и ключом `1c.databases.discovery`.
2. Внутри создайте **Item Prototype**: `1c.db.status[{#DBNAME}]`.
3. Добавьте Item Prototypes для блокировок: `1c.db.sessions_lock[{#DBNAME}]` и `1c.db.jobs_lock[{#DBNAME}]`.
4. Теперь при добавлении новой базы в 1С, Zabbix сам создаст для нее мониторинг через час (или принудительно).

**LLD для серверов лицензирования**: ключ `1c.licenceservers.discovery`. Макросы: `{#LCSERVER}` — хост, `{#LCSERVICE}` — имя службы.

## 3. Спецификация метрик (Keys)

> [!NOTE]
> Справочная таблица **всех 27 отправляемых ключей** (источник: `ZabbixReportService.cs`):

| Ключ | Тип | Эшелон | Описание |
| :--- | :---: | :---: | :--- |
| `1c.monitor.up` | 0/1 | Fast\* | Heartbeat при первом старте |
| `1c.monitor.cycle_time` | Float | Fast | Время цикла (сек.) |
| `1c.databases.errors` | Целое | Fast | Недоступных баз |
| `1c.services.errors` | Целое | Fast | Остановленных служб |
| `1c.monitor.error` | 0/1 | Fast | 1 = любой кластер недоступен |
| `1c.service.status[Server,Service]` | 0/1 | Fast | Статус службы |
| `1c.service.pid[Server,Service]` | Целое | Fast | PID процесса |
| `1c.service.restarted[Server,Service]` | 0/1 | Fast\* | 1 = перезапуск обнаружен |
| `1c.db.status[DBName]` | 0/1 | Fast | Доступность базы |
| `1c.db.sessions_lock[DBName]` | 0/1 | Fast | Блокировка сессий |
| `1c.db.jobs_lock[DBName]` | 0/1 | Fast | Блокировка рег.заданий |
| `1c.server.cpu.critical[Server]` | 0/1 | Fast | CPU > порога |
| `1c.server.ram.critical[Server]` | 0/1 | Fast | RAM > порога |
| `1c.server.disk.critical[Server,Disk]` | 0/1 | Fast | Диск > порога |
| `1c.server.uptime[Server]` | Целое | Fast | Аптайм ОС (сек.) |
| `system.disk.free[Server,Disk]` | Float | Fast | Свободное место (Гб) |
| `zabbix.sender.payload_size` | Целое | Fast | Размер пакета (байт) |
| `1c.databases.total` | Целое | Detailed | Всего баз |
| `1c.sessions.total` | Целое | Detailed | Всего сессий |
| `1c.locks.total` | Целое | Detailed | Всего блокировок |
| `1c.sessions.idle` | Целое | Detailed | Idle-сессий суммарно |
| `1c.db.sessions[DBName]` | Целое | Detailed | Сессий в конкретной базе |
| `1c.db.sessions.heavy[DBName]` | Целое | Detailed | Тяжёлых сессий (> 2ГБ) |
| `1c.db.connections[DBName]` | Целое | Detailed | Всего подключений к базе |
| `1c.db.jobs.failed[DBName]` | Целое | Detailed | Упавших заданий (если > 0) |
| `1c.databases.discovery` | JSON | LLD | Автообнаружение баз |
| `1c.services.discovery` | JSON | LLD | Автообнаружение служб |

> \* Отправляются только при факте события: `monitor.up` — при первом цикле, `service.restarted` — при смене PID.


### 3.1. Системные и инфраструктурные
| Ключ | Назначение |
| :--- | :--- |
| `1c.monitor.up` | Heartbeat при старте |
| `1c.monitor.cycle_time` | Время цикла (сек.) |
| `1c.databases.errors` | Недоступных баз |
| `1c.services.errors` | Остановленных служб |
| `1c.monitor.error` | 1 = любой кластер недоступен |
| `1c.databases.total` | Всего баз (Detailed) |
| `1c.sessions.total` | Всего сессий (Detailed) |
| `1c.locks.total` | Всего блокировок (Detailed) |
| `1c.sessions.idle` | Idle-сессий суммарно (Detailed) |
| `1c.server.cpu.critical[Srv]` | 1 = CPU > порога |
| `1c.server.ram.critical[Srv]` | 1 = RAM > порога |
| `1c.server.disk.critical[Srv,Disk]` | 1 = диск > порога |
| `1c.server.uptime[Srv]` | Аптайм ОС (сек.) |
| `system.disk.free[Srv,Disk]` | Свободное место (Гб) |
| `zabbix.sender.payload_size` | Размер последнего пакета (байт) |

### 3.2. Мониторинг служб 1С
Для каждой службы отправляются три метрики: статус, PID и флаг перезапуска.

*   **Status**: `1c.service.status[Server,ServiceName]` (1 — Running, 0 — Stopped).
*   **PID**: `1c.service.pid[Server,ServiceName]` (отправляется если PID заполнен).
*   **Restarted**: `1c.service.restarted[Server,ServiceName]` (1 = перезапуск, отправляется только при факте).

> [!TIP]
> Для триггера изменения PID в Zabbix: `change(/host/1c.service.pid[...])=1`.


### 3.3. Мониторинг информационных баз
| Ключ | Тип | Значение | Интерпретация |
| :--- | :--- | :--- | :--- |
| `1c.db.status[{#DBNAME}]` | Трапер | 0 / 1 | Доступность базы (1 = онлайн, 0 = недоступна). |
| `1c.db.sessions_lock[{#DBNAME}]` | Трапер | 0 / 2 | Блокировка **сессий**: 0=открыта, 2=сессии заблокированы (High). |
| `1c.db.jobs_lock[{#DBNAME}]` | Трапер | 0 / 2 | Блокировка **рег. заданий**: 0=разрешены, 2=заблокированы (High). |
| `1c.db.sessions[{#DBNAME}]` | Трапер | Count | Сессий в базе (Detailed Tier). |
| `1c.db.sessions.heavy[{#DBNAME}]` | Трапер | Count | Количество «тяжёлых» сессий (RAM > 2 ГБ). |
| `1c.db.connections[{#DBNAME}]` | Трапер | Count | Общее количество физических подключений к базе. |
| `1c.db.jobs.failed[{#DBNAME}]` | Трапер | Count | Упавших заданий — если > 0 (Detailed). |


#### 3.3.1. Настройка триггеров Zabbix для блокировок

> [!IMPORTANT]
> Ключи блокировок (`sessions_lock`, `jobs_lock`) передаются через LLD.  
> Item Prototype нужно создать внутри Discovery Rule `1c.databases.discovery`.

**Item Prototype — блокировка сессий:**
```
Имя: Блокировка сессий — {#DBNAME}
Ключ: 1c.db.sessions_lock[{#DBNAME}]
Тип: Zabbix trapper | Тип данных: Числовой (unsigned)
Интервал обновления: не важен (Push)
```

**Item Prototype — блокировка рег. заданий:**
```
Имя: Блокировка рег.заданий — {#DBNAME}
Ключ: 1c.db.jobs_lock[{#DBNAME}]
Тип: Zabbix trapper | Тип данных: Числовой (unsigned)
```

**Trigger Prototype — блокировка сессий:**
```
Имя: БД {#DBNAME}: сессии заблокированы
Выражение: last(/monitoring_1c_databases/1c.db.sessions_lock[{#DBNAME}])=2
Серьёзность: High
```

**Trigger Prototype — блокировка рег. заданий:**
```
Имя: БД {#DBNAME}: регламентные задания заблокированы
Выражение: last(/monitoring_1c_databases/1c.db.jobs_lock[{#DBNAME}])=2
Серьёзность: Warning
```

**Trigger Prototype — обе блокировки одновременно (полная блокировка):**
```
Имя: БД {#DBNAME}: ПОЛНАЯ БЛОКИРОВКА
Выражение: last(/monitoring_1c_databases/1c.db.sessions_lock[{#DBNAME}])=1 and last(/monitoring_1c_databases/1c.db.jobs_lock[{#DBNAME}])=1
Серьёзность: Disaster
```

---

### 3.5. Серверы лицензирования (HASP / Guardant / SentinelLM)
Службы из списка `LicenceServiceNames` на серверах из `LicenceServers` мониторируются через WMI отдельно от 1С-кластеров.

| Ключ | Значение | Интерпретация |
| :--- | :--- | :--- |
| `1c.licence.service.status[Server,Service]` | 0 / 1 | Статус службы ключей (1 — Running, 0 — Stopped). |
| `1c.licence.service.pid[Server,Service]` | Целое | PID процесса. |
| `1c.licence.service.restarted[Server,Service]` | 0 / 1 | 1 — если зафиксирована смена PID. |
| `1c.licence.server.cpu.critical[Server]` | 0 / 1 | Критическая нагрузка CPU на сервере ключей. |
| `1c.licence.server.ram.critical[Server]` | 0 / 1 | Критическая нагрузка RAM. |
| `1c.licence.server.disk.critical[Server,Disk]` | 0 / 1 | Заполнение диска. |
| `1c.licence.servers.errors` | Целое | Суммарное кол-во остановленных licence-служб. |

**Пример триггера: служба ключей остановлена**
```text
last(/monitoring_1c_databases/1c.licence.service.status[{#LCSERVER},{#LCSERVICE}])=0
```

**Пример триггера: перезапуск службы ключей**
```text
last(/monitoring_1c_databases/1c.licence.service.restarted[{#LCSERVER},{#LCSERVICE}])=1
```

---

### 3.4. Самомониторинг приложения
Система автоматически отслеживает состояние собственной службы `OneSMonitor`. 
- Ключи метрик идентичны стандартным: `1c.service.status[Server,OneSMonitor]` и `1c.service.pid[Server,OneSMonitor]`.
- Метрики отправляются для того контура (Environment), к которому привязан сервер, на котором развернуто приложение.

---

## 4. Конфигурация в интерфейсе Zabbix

### Шаг 1: Создание узла сети
Имя узла (Host Name) должно **строго** соответствовать параметру `DefaultHostName` из конфига (например, `monitoring_1c_databases`).

### Шаг 2: Создание элементов данных (Items)
Тип элемента: **Zabbix trapper**.
Тип информации: **Numeric (unsigned)** или **Numeric (float)** согласно спецификации.

### Шаг 3: Настройка алертинга (Triggers)

**Критическая проблема: Служба остановлена**
```text
last(/monitoring_1c_databases/1c.service.status[{#SERVER},{#SVC}])=0
```

**Информационное событие: Перезапуск службы (по флагу)**
```text
last(/monitoring_1c_databases/1c.service.restarted[{#SERVER},{#SVC}])=1
```

**Информационное событие: Перезапуск службы (по смене PID)**
```text
last(/monitoring_1c_databases/1c.service.pid[{#SERVER},{#SVC}])<>prev(/monitoring_1c_databases/1c.service.pid[{#SERVER},{#SVC}])
```
*Настройка: «OK event generation: Recovery expression» — когда статус равен 1.*

**Критическая проблема: Ресурсы исчерпаны (>30 мин)**
```text
last(/monitoring_1c_databases/1c.server.cpu.critical[{#SERVER}])=1
```
*Рекомендуется установить в Zabbix длительность хранения истории для этих метрик не менее 90 дней.*

---

### 3.4. РћСЃРѕР±РµРЅРЅРѕСЃС‚Рё РјРѕРЅРёС‚РѕСЂРёРЅРіР° СЃРµСЂРІРµСЂРѕРІ RemoteApp (Work Resources)

Р”Р»СЏ С‚РµСЂРјРёРЅР°Р»СЊРЅС‹С… СЃРµСЂРІРµСЂРѕРІ RemoteApp (Work Resources) РёСЃРїРѕР»СЊР·СѓСЋС‚СЃСЏ С‚Рµ Р¶Рµ СЃР°РјС‹Рµ СЃРёСЃС‚РµРјРЅС‹Рµ РєР»СЋС‡Рё Р°РїРїР°СЂР°С‚РЅРѕРіРѕ РјРѕРЅРёС‚РѕСЂРёРЅРіР°, С‡С‚Рѕ Рё РґР»СЏ СЃРµСЂРІРµСЂРѕРІ 1РЎ:
- 1c.server.cpu.critical[Server] Рё 1c.server.cpu.warning[Server] вЂ” РєСЂРёС‚РёС‡РµСЃРєР°СЏ Рё РІС‹СЃРѕРєР°СЏ РЅР°РіСЂСѓР·РєР° РЅР° РїСЂРѕС†РµСЃСЃРѕСЂ.
- 1c.server.ram.critical[Server] Рё 1c.server.ram.warning[Server] вЂ” РєСЂРёС‚РёС‡РµСЃРєРѕРµ Рё РІС‹СЃРѕРєРѕРµ РїРѕС‚СЂРµР±Р»РµРЅРёРµ РѕРїРµСЂР°С‚РёРІРЅРѕР№ РїР°РјСЏС‚Рё.
- 1c.server.disk.critical[Server,Disk] Рё 1c.server.disk.warning[Server,Disk] вЂ” РЅРµС…РІР°С‚РєР° РјРµСЃС‚Р° РЅР° РґРёСЃРєР°С….
- system.disk.free[Server,Disk] вЂ” РѕР±СЉРµРј СЃРІРѕР±РѕРґРЅРѕРіРѕ РґРёСЃРєРѕРІРѕРіРѕ РїСЂРѕСЃС‚СЂР°РЅСЃС‚РІР° РІ Р“Р‘.
- 1c.server.uptime[Server] вЂ” РІСЂРµРјСЏ РЅРµРїСЂРµСЂС‹РІРЅРѕР№ СЂР°Р±РѕС‚С‹ С‚РµСЂРјРёРЅР°Р»Р° РІ СЃРµРєСѓРЅРґР°С….

РўР°РєРѕР№ РїРѕРґС…РѕРґ РїРѕР·РІРѕР»СЏРµС‚ РёСЃРїРѕР»СЊР·РѕРІР°С‚СЊ РґР»СЏ RemoteApp РјР°С€РёРЅ С‚Рµ Р¶Рµ С‚СЂРёРіРіРµСЂС‹ Рё С€Р°Р±Р»РѕРЅС‹ Zabbix, С‡С‚Рѕ Рё РґР»СЏ СЃРµСЂРІРµСЂРѕРІ РїСЂРёР»РѕР¶РµРЅРёР№ 1РЎ. РћС‚РїСЂР°РІРєР° РјРµС‚СЂРёРє РїСЂРѕРёСЃС…РѕРґРёС‚ РІ С„РѕРЅРѕРІРѕРј СЂРµР¶РёРјРµ РїРѕ СЂРµР·СѓР»СЊС‚Р°С‚Р°Рј РѕРїСЂРѕСЃР°, РёРЅС‚РµСЂРІР°Р» РєРѕС‚РѕСЂРѕРіРѕ СЂРµРіСѓР»РёСЂСѓРµС‚СЃСЏ РїР°СЂР°РјРµС‚СЂРѕРј CollectionIntervalSeconds in СЃРµРєС†РёРё WorkResources (РїРѕ СѓРјРѕР»С‡Р°РЅРёСЋ 900 СЃРµРєСѓРЅРґ).

---

## 5. Р”РёР°РіРЅРѕСЃС‚РёРєР° Рё РѕС‚Р»Р°РґРєР°

При отсутствии данных в Zabbix проверьте следующие этапы:
1.  **L3-связность**: Выполните `Test-NetConnection -ComputerName <Zabbix_IP> -Port 10051`.
2.  **L7-валидация**: В веб-интерфейсе OneSMonitor откройте раздел «Журнал Zabbix» для просмотра последнего отправленного JSON-пакета.
3.  **Диагностика ошибок**: При сбоях отправки (например, обрыв соединения или ошибка парсинга ответа Zabbix) в `app.log` записываются детальные данные: количество прочитанных байт, ожидаемое количество и код ошибки.
3.  **Zabbix Trapper**: Убедитесь, что на стороне Zabbix в поле «Allowed hosts» у Item-а не указан неверный адрес или оно пустое.
