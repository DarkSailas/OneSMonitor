# OneSMonitor → Grafana: Руководство администратора

## Общая информация

OneSMonitor не имеет прямого плагина для Grafana, но так как он отправляет все свои метрики в **Zabbix**, визуализацию в Grafana проще всего настроить через плагин **Zabbix для Grafana**.

## Архитектура
`OneSMonitor` → `Zabbix Sender (Trapper)` → `Zabbix DB` → `Grafana (Zabbix Data Source)`

---

## Шаг 1: Подключение источника данных

1. Установите плагин **Zabbix** в Grafana.
2. Добавьте новый Data Source типа `Zabbix`.
3. Укажите URL API вашего Zabbix (например, `http://zabbix.domain/api_jsonrpc.php`).
4. Введите учетные данные для доступа к API Zabbix.

---

## Шаг 2: Создание Дашборда

Рекомендуется создавать дашборд с использованием переменных (Variables) для фильтрации по базам данных и серверам.

### Рекомендуемые визуализации

#### 1. Активные сессии (Dynamic)
* **Тип**: Time Series
* **Group**: `1C:Предприятие` (или ваша группа в Zabbix)
* **Host**: `monitoring_1c_databases` (или ваш технический хост)
* **Application**: `*`
* **Item**: `/1c.sessions.total/`

#### 2. Статус баз данных (Table)
* **Тип**: Table
* **Item**: `/1c.db.status\[.*\]/`
* **Преобразование**: Используйте "Organize fields" и "Value mappings" (1 = OK, 0 = Ошибка).

#### 3. Использование лицензий (Pie Chart)
* **Тип**: Pie Chart
* **Item**: `/1c.licenses\[.*\]/` (регулярное выражение для всех типов лицензий)

#### 4. Топ нагруженных процессов rphost (Bar Gauge)
* **Тип**: Bar Gauge
* **Item**: `/1c.process.memory\[.*\]/`
* **Unit**: bytes (IEC)

#### 5. Использование системных ресурсов (Gauge / Time Series)
*   **CPU Load**: `/system.cpu.load\[.*\]/` (Unit: Percent)
*   **Free RAM**: `/system.ram.free\[.*\]/` (Unit: MBytes)
*   **Disk Free**: `/system.disk.free\[.*,Disk .*\]/` (Unit: GBytes, includes volume labels)
*   **Critical Alerts**: `/1c.server.*.critical\[.*\]/` (Unit: Boolean, uses duration-based logic)

---

## Шаг 3: Настройка алертинга

Хотя Grafana может генерировать свои алерты, рекомендуется использовать алертинг на стороне **Zabbix** (триггеры), так как данные поступают туда напрямую. Однако, если вы хотите использовать Grafana Alerts:

1. Создайте правило алертинга на основе запроса к Zabbix Data Source.
2. Условие: `last() == 0` для ключей `1c.db.status[*]`.
3. Настройте уведомления в Telegram/Slack/Email через Contact Points в Grafana.

---

## Полезные советы

* **Интервалы**: Убедитесь, что интервал обновления дашборда соответствует интервалу сбора данных в OneSMonitor (по умолчанию 60с).
* **Regex**: Активно используйте регулярные выражения в поле Item для группировки метрик по маске.
* **Template Variables**: Создайте переменную `$db` с запросом типа `Query` к Zabbix: `*.*.1c.db.status[*]`, чтобы динамически выбирать базы.

---

## Типовые проблемы

* **Нет данных**: Проверьте, что в Zabbix включен Trapper для соответствующих элементов.
* **Задержка**: Zabbix API может отдавать данные с небольшой задержкой. Для "real-time" используйте SignalR панель самого OneSMonitor.
