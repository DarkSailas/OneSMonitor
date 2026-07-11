// Подключение SignalR
const connection = new signalR.HubConnectionBuilder()
    .withUrl("/monitoringHub")
    .configureLogging(signalR.LogLevel.Information)
    .withAutomaticReconnect([0, 2000, 5000, 10000, 30000])
    .build();

// Состояние приложения (глобальные данные)
let allData = {
    databases: [],
    services: [],
    processes: [],
    sessions: [],
    licenses: [],
    serverMetrics: [],
    workResources: [], // RemoteApp/терминальные серверы
    criticalProblems: [], // Постоянные проблемы с TTL (время жизни)
    lastServiceStatus: {},  // Для обнаружения перезапусков: { "сервер:служба": статус }
    zabbixConfig: { criticalAlerts: { trackLocks: true, trackRestarts: true, persistenceCycles: 60 } }
};
let sortConfig = { key: null, direction: 'asc', tab: null };
let groupConfig = { databases: null, sessions: null, processes: 'clusterName' };
let activeLicenseApp = null;
let isFirstLoad = true;
let pinnedItems = JSON.parse(localStorage.getItem('pinnedItems') || '[]');

const paletteData = {
    visible: false,
    selectedIndex: 0,
    results: []
};

// ===== Версия для localStorage (сбрасывает устаревшие ключи) =====
const STORAGE_VERSION = 'v2';
function storageKey(key) {
    return `${STORAGE_VERSION}_${key}`;
}

// ===== СЕРВЕРЫ ЛИЦЕНЗИРОВАНИЯ (определено раньше, чтобы избежать ReferenceError) =====
const LICENCE_SERVICE_NAMES = [
    'licenceserver21', 'awusb', 'dgawencx', 'glds', 'hasp loader', 'hasplms',
    'sblicenceserver', 'guardant control center', 'vhclient'
];

function isLicenceService(svc) {
    if (!svc || !svc.serviceName) return false;
    const n = (svc.serviceName || '').toLowerCase();
    const d = (svc.displayName || '').toLowerCase();
    return LICENCE_SERVICE_NAMES.some(name => n.startsWith(name) || d.startsWith(name));
}

// ===== DOM-элементы =====
const $ = id => document.getElementById(id);
const currentUserEl = $('currentUser');
const searchInput = $('searchInput');
const sidebar = $('sidebar');

// ===== Аутентификация + RBAC =====
window.userPermissions = { tabs: ['*'], actions: ['*'], allowedServers: ['*'], isAdmin: true };

async function initAuth() {
    try {
        const r = await fetch('/api/auth/user');
        if (r.ok) {
            const u = await r.json();
            currentUserEl.textContent = u.username;
            window.currentUser = u.username;
            window.userPermissions = {
                tabs: u.tabs || ['*'],
                actions: u.actions || ['*'],
                allowedServers: u.allowedServers || ['*'],
                allowedEnvironments: u.allowedEnvironments || ['*'],
                allowedServices: u.allowedServices || ['*'],
                allowedDatabases: u.allowedDatabases || ['*'],
                isAdmin: u.isAdmin || false
            };
            applyPermissions();
            // Загружаем меню после применения прав
            loadMenu();
        }
        else { window.location.href = '/login.html'; }
    } catch { window.location.href = '/login.html'; }
}

function hasTab(tabName) {
    const p = window.userPermissions;
    return p.isAdmin || p.tabs.includes('*') || p.tabs.includes(tabName);
}

function hasAction(actionName) {
    const p = window.userPermissions;
    return p.isAdmin || p.actions.includes('*') || p.actions.includes(actionName);
}

function isServerAllowed(server) {
    const p = window.userPermissions;
    if (p.isAdmin || p.allowedServers.includes('*')) return true;
    return p.allowedServers.some(pattern => {
        if (pattern === '*') return true;
        if (pattern.endsWith('*')) {
            const prefix = pattern.slice(0, -1).toLowerCase();
            return server.toLowerCase().startsWith(prefix);
        }
        return server.toLowerCase() === pattern.toLowerCase();
    });
}

function isEnvAllowed(env) {
    const p = window.userPermissions;
    if (p.isAdmin || p.allowedEnvironments.includes('*')) return true;
    return p.allowedEnvironments.some(e => e.toLowerCase() === (env || 'PROD').toLowerCase());
}

/**
 * Проверяет, разрешена ли служба 1С для текущего пользователя.
 * Шаблон: "Server:ServiceName" — точное совпадение, "Server:*" — все службы на сервере.
 */
function isServiceAllowed(service) {
    const p = window.userPermissions;
    if (p.isAdmin || p.allowedServices.includes('*')) return true;
    const fullName = `${service.server}:${service.serviceName}`;
    return p.allowedServices.some(pattern => matchObjectPattern(fullName, pattern));
}

/**
 * Проверяет, разрешена ли база данных для текущего пользователя.
 * Шаблон: "Server:DbName" — точное совпадение, "*:DbName" — база с таким именем на любом сервере.
 */
function isDatabaseAllowed(db) {
    const p = window.userPermissions;
    if (p.isAdmin || p.allowedDatabases.includes('*')) return true;
    const fullName = `${db.server}:${db.name}`;
    return p.allowedDatabases.some(pattern => matchObjectPattern(fullName, pattern));
}

/**
 * Универсальная проверка шаблона "часть1:часть2" с поддержкой wildcard (*).
 * Части разделяются двоеточием. Каждая часть может быть "*" (любое значение).
 */
function matchObjectPattern(value, pattern) {
    if (pattern === '*') return true;
    const parts = value.split(':');
    const pats = pattern.split(':');
    for (let i = 0; i < Math.max(parts.length, pats.length); i++) {
        const v = (parts[i] || '').toLowerCase();
        const p = (pats[i] || '').toLowerCase();
        if (p === '*') continue;
        if (p.endsWith('*')) {
            if (!v.startsWith(p.slice(0, -1))) return false;
        } else {
            if (v !== p) return false;
        }
    }
    return true;
}

function applyPermissions() {
    // Скрытие навигационных табах
    document.querySelectorAll('.nav-item[data-tab]').forEach(el => {
        const tab = el.dataset.tab;
        el.style.display = hasTab(tab) ? '' : 'none';
    });
    // Скрытие секций табов
    document.querySelectorAll('.tab-content[id^="tab-"]').forEach(el => {
        const tab = el.id.replace('tab-', '');
        if (!hasTab(tab)) el.style.display = 'none';
    });
    // Скрытие кнопок действий по action-типу
    applyActionButtons();

    // Скрытие кнопок контуров, если доступ ограничен
    const envBtns = document.querySelector('.env-buttons');
    if (envBtns) {
        const p = window.userPermissions;
        if (!p.isAdmin && !p.allowedEnvironments.includes('*')) {
            const hasProd = p.allowedEnvironments.some(e => e.toUpperCase() === 'PROD');
            const hasDev = p.allowedEnvironments.some(e => e.toUpperCase() === 'DEV');

            if (!hasProd || !hasDev) {
                // Если нет доступа к одному из контуров, скрываем кнопки переключения
                envBtns.style.display = 'none';
                // Форсируем правильный активный контур
                if (hasProd) activeEnv = 'PROD';
                else if (hasDev) activeEnv = 'DEV';
            }
        }
    }
}

function applyActionButtons() {
    // Кнопки управления службами
    if (!hasAction('canControlServices')) {
        document.querySelectorAll('.action-btn[title="Запустить"], .action-btn[title="Остановить"], .action-btn[title="Перезапустить"]').forEach(b => b.style.display = 'none');
    }
    if (!hasAction('canRestartClean')) {
        document.querySelectorAll('.action-btn[title="Перезапуск + очистка кэша"]').forEach(b => b.style.display = 'none');
    }
    if (!hasAction('canKillProcesses')) {
        document.querySelectorAll('.action-btn[title="Завершить процесс"]').forEach(b => b.style.display = 'none');
    }
    if (!hasAction('canTerminateSessions')) {
        document.querySelectorAll('.action-btn[title="Завершить сессию"]').forEach(b => b.style.display = 'none');
    }
}

// ===== Загрузка меню с сервера =====
let menuItems = [];

async function loadMenu() {
    try {
        const r = await fetch('/api/menu');
        if (r.ok) {
            menuItems = await r.json();
            buildNavigation(menuItems);
        }
    } catch (e) {
        console.warn('Не удалось загрузить меню, используется стандартный набор', e);
        menuItems = getDefaultMenuItems();
        buildNavigation(menuItems);
    }
}

function getDefaultMenuItems() {
    return [
        { tab: 'overview',       title: 'Обзор',              icon: 'home',             showBadge: true,  order: 10 },
        { tab: 'servers',        title: 'Серверы',            icon: 'dns',              showBadge: true,  order: 20 },
        { tab: 'databases',      title: 'Базы',               icon: 'database',         showBadge: true,  order: 30 },
        { tab: 'services',       title: 'Службы 1С',          icon: 'vital_signs',      showBadge: true,  order: 40 },
        { tab: 'processes',      title: 'Процессы',           icon: 'memory',           showBadge: true,  order: 50 },
        { tab: 'sessions',       title: 'Сессии',             icon: 'group',            showBadge: true,  order: 60 },
        { tab: 'licenses',       title: 'Лицензии',           icon: 'badge',            showBadge: true,  order: 70 },
        { tab: 'licenceservers', title: 'Серверы лицензий',   icon: 'key',              showBadge: true,  order: 80 },
        { tab: 'ras',            title: 'Службы RAS',         icon: 'account_tree',     showBadge: true,  order: 90 },
        { tab: 'monitor',        title: 'OneS Monitor',       icon: 'settings_suggest', showBadge: false, order: 100 },
        { tab: 'zabbix',         title: 'Zabbix',             icon: 'monitoring',       showBadge: false, order: 110 },
        { tab: 'logs',           title: 'Файлы логов',        icon: 'folder_open',      showBadge: false, order: 120 },
        { tab: 'audit',          title: 'Журнал действий',    icon: 'assignment',       showBadge: false, order: 130 },
    ];
}

// Маппинг tab -> ID бейджа (для нестандартных случаев)
const BADGE_ID_MAP = {
    'licenceservers': 'LicenceServers'
};

function getBadgeId(tab) {
    if (BADGE_ID_MAP[tab]) return BADGE_ID_MAP[tab];
    return capitalizeFirstLetter(tab);
}

function buildNavigation(items) {
    const nav = document.querySelector('.sidebar-nav');
    if (!nav) return;

    // Сортируем по order
    items.sort((a, b) => (a.order || 0) - (b.order || 0));

    nav.innerHTML = items.map(item => {
        const badgeHtml = item.showBadge
            ? `<span class="nav-badge nav-badge-hidden" id="badge${getBadgeId(item.tab)}">0</span>`
            : '';
        const activeClass = item.tab === 'overview' ? ' active' : '';
        return `<a href="#" class="nav-item${activeClass}" data-tab="${item.tab}">
            <span class="material-symbols-sharp">${item.icon}</span><span>${esc(item.title)}</span>${badgeHtml}
        </a>`;
    }).join('');

    // Применяем права доступа к новым элементам
    applyPermissions();
}

// ===== Динамическое масштабирование таблиц =====
function adjustTableHeights() {
    const vh = window.innerHeight;

    document.querySelectorAll('.tab-content.active .table-wrap').forEach(wrap => {
        // Исключаем терминал и логи, у них своя логика
        if (wrap.closest('#tab-logs') || wrap.closest('#tab-terminal')) return;
        
        // Сброс высоты для точного расчета
        wrap.style.height = 'auto';
        wrap.style.maxHeight = 'none';
        
        const rect = wrap.getBoundingClientRect();
        // Вкладки могут быть скрыты, тогда rect.top == 0. 
        if (rect.top > 0 && rect.top < vh) {
            // 24px - это padding-bottom у .tab-content (1.5rem), + немного запаса (10px) 
            const margin = 35; 
            const availableHeight = vh - rect.top - margin;
            const calcHeight = Math.max(availableHeight, 200);

            wrap.style.boxSizing = 'border-box';
            wrap.style.maxHeight = `${calcHeight}px`;
            wrap.style.height = `${calcHeight}px`;
            wrap.style.overflowX = 'auto';
            wrap.style.overflowY = 'auto';
        }
    });

    // Специальная высота для консоли логов
    const logsConsole = $('logsConsole');
    if (logsConsole && logsConsole.closest('.tab-content.active')) {
        const rect = logsConsole.getBoundingClientRect();
        if (rect.top > 0 && rect.top < vh) {
            logsConsole.style.height = `${vh - rect.top - 35}px`;
        }
    }

    // Подгонка терминала (размер теперь контролируется Flexbox CSS)
    const terminalOutput = $('terminalOutput');
    if (terminalOutput && window.term && window.fitAddon) {
        setTimeout(() => window.fitAddon.fit(), 100);
    }
}

window.addEventListener('resize', adjustTableHeights);
document.addEventListener('DOMContentLoaded', adjustTableHeights);

// Расширяем метод переключения табов для пересчета высоты
const originalShowTab = window.showTab;
window.showTab = function(tabId) {
    if (typeof originalShowTab === 'function') originalShowTab(tabId);
    setTimeout(adjustTableHeights, 50);
};

// Методы SignalR
async function start() {
    try {
        await connection.start();
        console.log("SignalR Connected.");
    }
    catch (e) {
        console.log("SignalR Error:", e);
        setTimeout(start, 5000);
    }
}

// Удален код Chart.js и xterm.js

// Обработка общего статуса кластера (UpdateFullStatus)
function handleFullStatusUpdate(rawData) {
    if (!rawData) return;
    const sync = $('syncIndicator');
    if (sync) sync.style.display = 'flex';

    // Единая нормализация (PascalCase -> camelCase) для всего объекта (UI-02)
    const data = deepNorm(rawData);
    
    if (data.appService) allData.appService = data.appService;

    if (data.databases && data.databases.length > 0) 
        allData.databases = mergeCollections(allData.databases, data.databases, d => `${d.server}:${d.name}`);
    if (data.services && data.services.length > 0) 
        allData.services = mergeCollections(allData.services, data.services, s => `${s.server}:${s.serviceName}`);
    if (data.processes && data.processes.length > 0) 
        allData.processes = mergeCollections(allData.processes, data.processes, p => `${p.server}:${p.pid || p.internalId}`);
    
    if (data.sessions) allData.sessions = data.sessions;
    if (data.licenses) allData.licenses = data.licenses;
    if (data.serverMetrics && data.serverMetrics.length > 0) 
        allData.serverMetrics = mergeCollections(allData.serverMetrics, data.serverMetrics, m => m.server);
    
    if (data.workResources) allData.workResources = data.workResources;
    
    allData.rasServices = data.rasServices || [];

    // Метаданные Zabbix
    const zs = data.zabbixStatus || data.ZabbixStatus || data;
    const dot = $('zabbixDot');
    const lbl = $('zabbixLastSend');
    const addr = $('zabbixAddr');

    if (dot) dot.className = 'zabbix-dot ok';
    allData.zabbixHost = zs.zabbixHost || zs.ZabbixHost;
    allData.zabbixServer = zs.zabbixServer || zs.ZabbixServer;
    allData.zabbixInterval = zs.zabbixInterval || zs.ZabbixInterval;
    allData.lastZabbixTime = zs.lastTime || zs.LastTime || zs.lastZabbixTime || zs.LastZabbixTime;

    if (data.zabbixConfig) allData.zabbixConfig = norm(data.zabbixConfig);
    if (lbl && allData.lastZabbixTime) lbl.textContent = allData.lastZabbixTime;
    
    if (addr) {
        if (allData.zabbixServer && allData.zabbixServer !== 'N/A') addr.textContent = allData.zabbixServer;
        else if (allData.zabbixHost && allData.zabbixHost !== 'N/A') addr.textContent = allData.zabbixHost;
    }

    if (zs.zabbixHistory || zs.ZabbixHistory) {
        const hist = (zs.zabbixHistory || zs.ZabbixHistory).map(h => norm(h));
        renderZabbixStatus({
            lastJson: zs.lastJson || zs.LastJson,
            lastTime: zs.lastTime || zs.LastTime,
            lastSizeBytes: zs.lastSizeBytes || zs.LastSizeBytes,
            history: hist,
            duration: zs.duration || zs.Duration,
            sendDuration: zs.sendDuration || zs.SendDuration,
            agentAddress: zs.zabbixServer || zs.ZabbixServer || zs.zabbixHost || zs.ZabbixHost || '—'
        });
    }

    const syncIntervalInput = $('zabbixInterval');
    if (syncIntervalInput && (data.zabbixInterval || data.ZabbixInterval)) {
        syncIntervalInput.value = data.zabbixInterval || data.ZabbixInterval;
    }

    allData.clusterStatus = data.clusterStatus || data.ClusterStatus || {};
    allData.lockExcludedDatabases = data.lockExcludedDatabases || data.LockExcludedDatabases || [];
    isFirstLoad = false;

    console.log("[SignalR] Received FullStatus update", Object.keys(allData));
    analyzeCriticalProblems(allData, data);

    // Рендер таблиц и обновление графиков
    renderAll();
    updateHealthChart(data.healthHistory || []);
    updateChartsData(data.serverMetrics || []);

    if (activeTab === 'topology') initTopologyGraph();
}

connection.on("UpdateFullStatus", (rawData) => {
    handleFullStatusUpdate(rawData);
});

// Обработчик обновления Work Resources (RemoteApp серверы)
connection.on("UpdateWorkResources", (data) => {
    allData.workResources = data;
    if (activeTab === 'workresources') {
        renderWorkResources(data);
    }
    // Обновляем время последнего обновления
    const el = $('wrLastUpdate');
    if (el) el.textContent = '🕐 ' + new Date().toLocaleTimeString();
});

// ===== WORK RESOURCES: Рендеринг карточек серверов и таблицы процессов =====

function renderWorkResources(data) {
    renderWrCards(data);
    updateWrServerFilter(data);
    renderWrProcessTable(data);
}

// Рендеринг плиток серверов
function renderWrCards(data) {
    const container = $('wrServerCards');
    if (!container) return;

    if (!data || data.length === 0) {
        container.innerHTML = '<div class="empty-state" style="grid-column:1/-1; padding:2rem;">' +
            '<span class="material-symbols-sharp" style="font-size:2rem; opacity:0.3; display:block; margin-bottom:0.5rem;">desktop_windows</span>' +
            'Нет данных. Ожидание первого сбора...</div>';
        return;
    }

    container.innerHTML = data.map(m => {
        const isOffline = !m.isOnline;
        const cardClass = isOffline ? 'wr-server-card wr-offline' : 'wr-server-card';

        // RDP статус
        let rdpClass = 'err', rdpLabel = m.rdpStatus || 'N/A';
        if (m.rdpStatus === 'Open') { rdpClass = 'ok'; rdpLabel = 'RDP ✓'; }
        else if (m.rdpStatus === 'Closed' || m.rdpStatus === 'Offline') { rdpClass = 'err'; rdpLabel = 'RDP ✗'; }
        else { rdpClass = 'warn'; rdpLabel = m.rdpStatus || 'N/A'; }

        // CPU
        const cpuVal = m.cpuLoad != null ? m.cpuLoad.toFixed(1) : '—';
        const cpuPct = m.cpuLoad != null ? Math.min(m.cpuLoad, 100) : 0;
        const cpuBarCls = cpuPct > 90 ? 'err' : (cpuPct > 75 ? 'warn' : 'ok');
        const cpuValCls = cpuPct > 90 ? 'wr-val-err' : (cpuPct > 75 ? 'wr-val-warn' : '');

        // RAM
        const ramUsedPct = m.totalRamMb > 0 ? ((1 - m.freeRamMb / m.totalRamMb) * 100) : 0;
        const ramPct = Math.min(ramUsedPct, 100);
        const ramBarCls = ramPct > 90 ? 'err' : (ramPct > 75 ? 'warn' : 'ok');
        const ramValCls = ramPct > 90 ? 'wr-val-err' : (ramPct > 75 ? 'wr-val-warn' : '');
        const ramFreeStr = m.totalRamMb > 0 ? fmtBytes(m.freeRamMb * 1024 * 1024) + ' / ' + fmtBytes(m.totalRamMb * 1024 * 1024) : '—';

        // Диски — только проблемные (usedPct >= 75)
        let disksHtml = '';
        if (m.disks && m.disks.length > 0) {
            const problemDisks = m.disks.filter(d => {
                const usedPct = d.sizeGb > 0 ? Math.round(((d.sizeGb - d.freeGb) / d.sizeGb) * 100) : 0;
                return usedPct >= 75;
            });
            problemDisks.forEach(d => {
                const usedPct = d.sizeGb > 0 ? Math.round(((d.sizeGb - d.freeGb) / d.sizeGb) * 100) : 0;
                const diskCls = usedPct >= 90 ? 'err' : 'warn';
                const diskLabel = d.label ? `${esc(d.name)} [${esc(d.label)}]` : esc(d.name);
                disksHtml += `<div class="wr-card-disk">
                    <div class="wr-card-disk-label">
                        <span class="material-symbols-sharp" style="font-size:0.75rem; ${diskCls === 'err' ? 'color:var(--error)' : 'color:var(--warning)'}">database</span>
                        ${diskLabel}
                    </div>
                    <div class="wr-card-disk-bar">
                        <div class="fill ${diskCls}" style="width:${usedPct}%"></div>
                    </div>
                    <div class="wr-card-disk-pct ${diskCls === 'err' ? 'wr-val-err' : 'wr-val-warn'}">${usedPct}%</div>
                </div>`;
            });
        }

        // Uptime
        const uptimeStr = m.uptimeSeconds ? fmtUptime(m.uptimeSeconds) : '';

        // Количество пользователей и процессов
        const userSet = new Set();
        (m.processes || []).forEach(p => { if (p.userName) userSet.add(p.userName); });
        const procCount = (m.processes || []).length;
        const userCount = userSet.size;

        const updatedAt = m.updatedAt ? new Date(m.updatedAt).toLocaleTimeString() : '';

        return `<div class="${cardClass}">
            <div class="wr-card-header">
                <div class="wr-card-host">
                    <span class="material-symbols-sharp">${isOffline ? 'cloud_off' : 'desktop_windows'}</span>
                    ${esc(m.server)}
                </div>
                <span class="wr-card-rdp ${rdpClass}">
                    <span class="material-symbols-sharp" style="font-size:0.8rem;">${m.rdpStatus === 'Open' ? 'check_circle' : 'cancel'}</span>
                    ${rdpLabel}
                </span>
            </div>
            <div class="wr-card-metrics">
                <div class="wr-card-metric">
                    <div class="wr-card-metric-label">CPU</div>
                    <div class="wr-card-metric-value ${cpuValCls}">${cpuVal}%</div>
                    <div class="wr-card-metric-bar"><div class="fill ${cpuBarCls}" style="width:${cpuPct}%"></div></div>
                </div>
                <div class="wr-card-metric">
                    <div class="wr-card-metric-label">RAM</div>
                    <div class="wr-card-metric-value ${ramValCls}">${ramFreeStr}</div>
                    <div class="wr-card-metric-bar"><div class="fill ${ramBarCls}" style="width:${ramPct}%"></div></div>
                </div>
            </div>
            ${disksHtml ? `<div class="wr-card-disks">${disksHtml}</div>` : ''}
            <div class="wr-card-footer">
                <div class="wr-card-users">
                    <span class="material-symbols-sharp">group</span>
                    <span>${userCount} польз. / ${procCount} проц.</span>
                </div>
                <div class="wr-card-footer-right">
                    ${uptimeStr ? `<span class="wr-card-uptime" title="Uptime"><span class="material-symbols-sharp" style="font-size:0.75rem;">schedule</span> ${uptimeStr}</span>` : ''}
                    <span class="wr-card-time">${updatedAt}</span>
                </div>
            </div>
        </div>`;
    }).join('');
}


// Обновление фильтра по серверам
function updateWrServerFilter(data) {
    const sel = $('wrServerFilter');
    if (!sel) return;

    const currentVal = sel.value;
    const servers = data && data.length > 0
        ? [...new Set(data.map(m => m.server).filter(Boolean))].sort()
        : [];

    sel.innerHTML = '<option value="ALL">Все серверы</option>' +
        servers.map(s => `<option value="${esc(s)}" ${s === currentVal ? 'selected' : ''}>${esc(s)}</option>`).join('');
}


// Рендеринг таблицы процессов
function renderWrProcessTable(data) {
    const tbody = $('workResourcesBody');
    if (!tbody) return;

    const selServer = $('wrServerFilter');
    const filterServer = selServer ? selServer.value : 'ALL';

    // Собираем все процессы с информацией о сервере
    let allProcs = [];
    if (data && data.length > 0) {
        data.forEach(m => {
            if (m.processes && m.processes.length > 0) {
                m.processes.forEach(p => {
                    allProcs.push({
                        ...p,
                        _server: m.server,
                        _serverOnline: m.isOnline
                    });
                });
            }
        });
    }

    // Фильтр по серверу
    if (filterServer !== 'ALL') {
        allProcs = allProcs.filter(p => p._server === filterServer);
    }

    const procCountEl = $('wrProcCount');
    if (procCountEl) {
        procCountEl.textContent = `Всего: ${allProcs.length} процессов`;
    }

    if (allProcs.length === 0) {
        tbody.innerHTML = '<tr><td colspan="7" class="empty-state">' +
            '<span class="material-symbols-sharp">info</span> ' +
            (filterServer !== 'ALL' ? 'Нет процессов на выбранном сервере' : 'Нет активных процессов 1С') +
            '</td></tr>';
        return;
    }

    // Группируем по серверу
    const groups = {};
    allProcs.forEach(p => {
        const host = p._server || 'Unknown';
        if (!groups[host]) groups[host] = [];
        groups[host].push(p);
    });

    const groupKeys = Object.keys(groups).sort((a, b) => a.localeCompare(b));

    let globalIdx = 1;
    tbody.innerHTML = groupKeys.map(host => {
        const rows = groups[host].map(p => {
            const idx = globalIdx++;
            const memStr = p.memoryMb > 0 ? p.memoryMb + ' MB' : '—';
            // commandLine теперь содержит только имя БД (возвращается из ShortenCommandLine на бэкенде)
            const dbName = p.commandLine && p.commandLine !== '—' ? p.commandLine : '';

            return `<tr>
                <td>
                    <div style="display:flex;align-items:center;gap:6px;">
                        <span class="material-symbols-sharp" style="font-size:1rem;color:var(--text-muted)">person</span>
                        <span style="font-weight:500;">${esc(p.userName || '?')}</span>
                    </div>
                </td>
                <td><code style="font-size:0.8rem;">${esc(host)}</code></td>
                <td><span class="proc-badge">${esc(p.processName || '—')}</span></td>
                <td style="max-width:400px; overflow:hidden; text-overflow:ellipsis; white-space:nowrap;"
                    title="${esc(dbName || '—')}">
                    <code style="font-size:0.8rem; font-weight:500;">${esc(dbName || '—')}</code>
                </td>
                <td style="font-family:monospace; font-size:0.8rem; opacity:0.7;">${p.pid || '—'}</td>
                <td style="font-size:0.8rem;">${memStr}</td>
                <td>
                    <div class="row-actions">
                        <button class="action-btn" onclick="terminateProcess('${esc(host)}', ${p.pid})"
                            title="Завершить процесс PID=${p.pid}" style="color:var(--error)">
                            <span class="material-symbols-sharp">close</span>
                        </button>
                        ${p.userName ? `<button class="action-btn action-btn-session" onclick="terminateUserSession('${esc(host)}', '${esc(p.userName)}')"
                            title="Завершить сеанс пользователя ${esc(p.userName)} на ${esc(host)}" style="color:var(--warning);">
                            <span class="material-symbols-sharp" style="font-size:1rem;">logout</span>
                        </button>` : ''}
                    </div>
                </td>
            </tr>`;
        }).join('');

        const hasOffline = !data.find(m => m.server === host)?.isOnline;
        return `<tr class="group-header" ${hasOffline ? 'style="border-left:3px solid var(--error)"' : ''}>
            <td colspan="7">
                <span class="material-symbols-sharp">dns</span>
                ${esc(host)}
                <span style="opacity:0.5;font-size:0.75rem;font-weight:400">
                    (Процессов: ${groups[host].length}${hasOffline ? ' ⚠ офлайн' : ''})
                </span>
                <button class="action-btn" style="margin-left:8px; color:var(--error);"
                    onclick="terminateAllServerProcs('${esc(host)}')" title="Завершить все процессы на сервере">
                    <span class="material-symbols-sharp" style="font-size:1rem;">power_settings_new</span>
                </button>
            </td>
        </tr>
        ${rows}`;
    }).join('');
}

// Ручное обновление Work Resources
async function refreshWorkResources() {
    try {
        const resp = await fetch('/api/workresources/collect', { method: 'POST' });
        if (resp.ok) {
            showToast('Сбор данных запущен', 'info');
        } else {
            showToast('Ошибка запуска сбора', 'error');
        }
    } catch (e) {
        showToast('Ошибка: ' + e.message, 'error');
    }
}

// Завершение процесса 1С на RemoteApp сервере
async function terminateProcess(server, pid) {
    if (!confirm(`Завершить процесс PID=${pid} на ${server}?`)) return;
    try {
        const resp = await fetch('/api/workresources/terminate', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ server, pid })
        });
        const result = await resp.json();
        if (resp.ok) {
            showToast(result.message || 'Процесс завершён', 'success');
            setTimeout(refreshWorkResources, 2000);
        } else {
            showToast(result.error || 'Ошибка завершения', 'error');
        }
    } catch (e) {
        showToast('Ошибка: ' + e.message, 'error');
    }
}

// Завершение всех процессов 1С на сервере
async function terminateAllServerProcs(server) {
    if (!confirm(`Завершить ВСЕ процессы 1С на ${server}? Это может привести к потере несохранённых данных пользователей!`)) return;
    const data = allData.workResources || [];
    const machine = data.find(m => m.server === server);
    if (!machine || !machine.processes) return;

    let success = 0, fail = 0;
    for (const p of machine.processes) {
        try {
            const resp = await fetch('/api/workresources/terminate', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ server, pid: p.pid })
            });
            if (resp.ok) success++; else fail++;
        } catch { fail++; }
    }
    showToast(`Завершено: ${success}, ошибок: ${fail}`, fail > 0 ? 'warning' : 'success');
    setTimeout(refreshWorkResources, 2000);
}

// Завершение сеанса пользователя (все процессы 1С пользователя на сервере)
async function terminateUserSession(server, userName) {
    if (!confirm(`Завершить все процессы 1С пользователя ${userName} на ${server}?`)) return;
    try {
        const resp = await fetch('/api/workresources/terminate-session', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ server, userName })
        });
        const result = await resp.json();
        if (resp.ok) {
            showToast(result.message || `Сеанс пользователя ${userName} завершён`, 'success');
            setTimeout(refreshWorkResources, 2000);
        } else {
            showToast(result.error || 'Ошибка завершения сеанса', 'error');
        }
    } catch (e) {
        showToast('Ошибка: ' + e.message, 'error');
    }
}

function renderTableSkeleton(columnCount, rowCount = 5) {
    return ''; // Временно отключаем скелетоны для стабильности
}

let healthChartInstance = null;
function updateHealthChart(history) {
    const ctx = $('healthTimelineChartCanvas')?.getContext('2d');
    if (!ctx) return;

    const labels = history.map((_, i) => i);
    const data = history.map(h => h.score);

    if (healthChartInstance) {
        healthChartInstance.data.labels = labels;
        healthChartInstance.data.datasets[0].data = data;
        healthChartInstance.update('none');
        return;
    }

    // Если канвас изменился (например, при перерисовке), уничтожаем старый инстанс (UI-03)
    if (ctx.canvas._chartInstance) {
        ctx.canvas._chartInstance.destroy();
    }

    const gradient = ctx.createLinearGradient(0, 0, 0, 40);
    gradient.addColorStop(0, 'hsla(221, 83%, 53%, 0.3)');
    gradient.addColorStop(1, 'hsla(221, 83%, 53%, 0)');

    healthChartInstance = new Chart(ctx, {
        type: 'line',
        data: {
            labels: labels,
            datasets: [{
                data: data,
                borderColor: '#2563eb',
                borderWidth: 2,
                fill: true,
                backgroundColor: gradient,
                tension: 0.4,
                pointRadius: 0
            }]
        },
        options: {
            responsive: true,
            maintainAspectRatio: false,
            plugins: { legend: { display: false }, tooltip: { enabled: false } },
            scales: {
                x: { display: false },
                y: { display: false, min: 0, max: 100 }
            }
        }
    });

    // Сохраняем ссылку в канвасе для очистки
    ctx.canvas._chartInstance = healthChartInstance;
}

connection.on("UpdateZabbixStatus", (data) => {
    const lbl = $('zabbixLastSend');
    const addr = $('zabbixAddr');
    const cycleEl = $('zabbixCycleTime');
    const sizeEl = $('zabbixLastSize');
    const dot = $('zabbixDot');

    if (lbl && data.lastTime) lbl.textContent = data.lastTime;
    if (addr) {
        if (data.zabbixServer && data.zabbixServer !== 'N/A') addr.textContent = data.zabbixServer;
        else if (data.zabbixHost && data.zabbixHost !== 'N/A') addr.textContent = data.zabbixHost;
    }
    if (cycleEl && data.duration != null) cycleEl.textContent = data.duration.toFixed(1);

    if (sizeEl && data.lastSizeBytes) sizeEl.textContent = fmtBytes(data.lastSizeBytes);
    if (dot) dot.className = 'zabbix-dot ' + (data.status === 'OK' ? 'ok' : 'err');

    // Обновляем вкладку Zabbix если она активна
    if (activeTab === 'zabbix') {
        renderZabbixStatus({
            lastJson: data.lastJson,
            lastTime: data.lastTime,
            lastSizeBytes: data.lastSizeBytes,
            history: data.history
        });
    }
});

// История критических событий (хранится в localStorage)
let criticalHistory = JSON.parse(localStorage.getItem('onesmonitor_history') || '[]');

// Логика отслеживания критических проблем (блокировки, перезапуски, ресурсы)
function analyzeCriticalProblems(data, newData = {}) {
    const config = data.zabbixConfig?.criticalAlerts || {};
    const trackLocks = config.trackLocks !== false;
    const trackRestarts = config.trackRestarts !== false;
    const ttlCycles = config.persistenceCycles || 60;

    // 1. Помечаем проблемы для проверки разрешения
    if (!data.criticalProblems) data.criticalProblems = [];

    // Список ID, которые мы обнаружили в этом цикле
    const detectedIds = new Set();

    // 2. Блокировки баз
    if (trackLocks) {
        const excludedDbs = (data.lockExcludedDatabases || []).map(d => (d || '').toLowerCase());

        data.databases.forEach(db => {
            if (excludedDbs.includes((db.name || '').toLowerCase())) return;

            const isProd = (db.environment || 'PROD').toUpperCase() === 'PROD';
            if (!isProd) return;
            
            const alertType = 'error'; // Для прода всегда критично

            const sDenyOn = (db.sessionsDeny || '').toLowerCase() === 'on';
            if (sDenyOn) {
                const id = `lock_sessions:${db.server}:${db.name}`;
                detectedIds.add(id);
                addOrUpdateProblem(data, {
                    id: id,
                    type: alertType,
                    tag: 'LOCK_S',
                    title: `Блокировка сеансов: ${db.name}`,
                    detail: `Начало новых сеансов запрещено <span class="problem-server">[${db.server}]</span>`,
                    icon: 'person_off'
                });
            }

            const jDenyOn = (db.scheduledJobsDeny || '').toLowerCase() === 'on';
            if (jDenyOn) {
                const id = `lock_jobs:${db.server}:${db.name}`;
                detectedIds.add(id);
                addOrUpdateProblem(data, {
                    id: id,
                    type: alertType,
                    tag: 'LOCK_J',
                    title: `Блокировка заданий: ${db.name}`,
                    detail: `Выполнение регламентных заданий запрещено <span class="problem-server">[${db.server}]</span>`,
                    icon: 'event_busy'
                });
            }
        });
    }

    // 3. Состояние и перезапуски служб
    if (trackRestarts) {
        data.services.forEach(svc => {
            const key = `${svc.server}:${svc.serviceName}`;

            if (svc.restarted) {
                const id = `restart:${key}`;
                detectedIds.add(id);
                addOrUpdateProblem(data, {
                    id: id,
                    type: 'info',
                    tag: 'RESTART',
                    title: `Служба перезапущена: ${svc.displayName}`,
                    detail: `Зафиксирована смена PID процесса <span class="problem-server">[${svc.server}]</span>`,
                    icon: 'history'
                });
            }

            if ((svc.status ?? 0) === 0) {
                const id = `stop:${key}`;
                detectedIds.add(id);
                addOrUpdateProblem(data, {
                    id: id,
                    type: 'error',
                    tag: 'SERVICE',
                    title: `Служба остановлена: ${svc.displayName}`,
                    detail: `Статус: ${svc.state || 'Stopped'} <span class="problem-server">[${svc.server}]</span>`,
                    icon: 'settings'
                });
            }
        });
    }

    // 4. Ошибки баз данных (Status 0)
    data.databases.filter(db => (db.status ?? 1) === 0).forEach(db => {
        const id = `db_err:${db.server}:${db.name}`;
        detectedIds.add(id);
        addOrUpdateProblem(data, {
            id: id,
            type: 'error',
            tag: 'DATABASE',
            title: `Ошибка БД: ${db.name}`,
            detail: `${db.message || 'Ошибка подключения'} <span class="problem-server">[${db.server}]</span>`,
            icon: 'database'
        });
    });

    // 5. Недоступность кластеров
    if (data.clusterStatus) {
        Object.entries(data.clusterStatus).forEach(([host, status]) => {
            if (status === 0) {
                const id = `cluster_down:${host}`;
                detectedIds.add(id);
                const [rasHost, rasPort] = host.split(':');
                const portNum = parseInt(rasPort, 10);
                const svcName = portNum === 1545 ? 'ragent' : portNum === 1540 ? 'rmngr' : 'ras';
                addOrUpdateProblem(data, {
                    id: id,
                    type: 'error',
                    tag: 'CLUSTER',
                    title: `Кластер недоступен: ${host}`,
                    detail: `Служба <b>${svcName}</b> (порт&nbsp;<b>${rasPort || '?'}</b>) не отвечает на хосте <span class="problem-server">${rasHost}</span>`,
                    icon: 'hub'
                });
            }
        });
    }

    // 6. Сбои рабочих процессов rphost
    data.processes.filter(p => ((p.running || 'yes') !== 'yes' || p.isEnable === false) && (p.failCount || 0) >= 10).forEach(p => {
        const id = `proc_err:${p.server}:${p.pid || p.internalId}`;
        detectedIds.add(id);
        addOrUpdateProblem(data, {
            id: id,
            type: 'error',
            tag: 'PROCESS',
            title: `Сбой рабочего процесса rphost (PID: ${p.pid || '?'})`,
            detail: `Кластер: ${p.clusterName} | Хост: ${p.host} <span class="problem-server">[${p.server}]</span>`,
            icon: 'developer_board'
        });
    });

    // 7. Ресурсы серверов и ПОРТЫ
    data.serverMetrics.forEach(m => {
        // Проверка портов
        if (m.ports) {
            Object.entries(m.ports).forEach(([port, open]) => {
                if (!open) {
                    const id = `port:${m.server}:${port}`;
                    detectedIds.add(id);
                    addOrUpdateProblem(data, {
                        id: id,
                        type: 'warning',
                        tag: 'HARDWARE',
                        title: `Порт ${port} закрыт`,
                        detail: `Проверка доступного TCP-порта на ${m.server} завершилась неудачно. <span class="problem-server">[${m.server}]</span>`,
                        icon: 'electric_bolt'
                    });
                }
            });
        }

        const activeArr = Array.isArray(m.activeAlerts) ? m.activeAlerts : (m.activeAlerts ? Object.values(m.activeAlerts) : []);
        const critArr = Array.isArray(m.criticalAlerts) ? m.criticalAlerts : (m.criticalAlerts ? Object.values(m.criticalAlerts) : []);

        const allAlertsFull = [
            ...critArr.map(a => ({ name: a, isCrit: true })),
            ...activeArr.map(a => ({ name: a, isCrit: false }))
        ];

        // Дедупликация: для каждого типа ресурса оставляем только наиболее критичный алерт.
        // Ключ — «тип»: CPU, RAM, Disk C: и т.д. Критический всегда вытесняет warning.
        const dedupMap = new Map(); // resourceKey → alert с наивысшим приоритетом
        allAlertsFull.forEach(a => {
            // Нормализуем имя к общему ключу ресурса
            let resourceKey = a.name
                .replace('_Critical', '')   // CPU_Critical → CPU
                .replace('_Warning', '')    // CPU_Warning → CPU (если есть)
                .trim();
            const existing = dedupMap.get(resourceKey);
            if (!existing || (a.isCrit && !existing.isCrit)) {
                dedupMap.set(resourceKey, a);
            }
        });
        const allAlerts = Array.from(dedupMap.values());

        if (allAlerts.length > 0) console.log(`[Alert] Server ${m.server} deduped alerts:`, allAlerts);

        allAlerts.forEach(alert => {
            let title = '';
            let detail = '';
            let icon = 'dns';
            let tag = 'HARDWARE';

            if (alert.name === 'CPU_Critical' || alert.name === 'CPU') {
                title = `CPU: ${alert.isCrit ? 'Критическая нагрузка' : 'Высокая нагрузка'}`;
                detail = `Загрузка > ${alert.isCrit ? (config.cpuCriticalThreshold || 95) : (config.cpuWarningThreshold || 90)}% <span class="problem-server">[${m.server}]</span>`;
                icon = 'developer_board';
            } else if (alert.name === 'RAM_Critical' || alert.name === 'RAM') {
                const ramUsedPct = m.totalRamMb > 0 ? Math.round((1.0 - m.freeRamMb / m.totalRamMb) * 100) : 0;
                title = `RAM: ${alert.isCrit ? 'Критическое использование' : 'Высокое использование'}`;
                const freeStr = m.freeRamMb > 1024 ? `${(m.freeRamMb / 1024).toFixed(1)} ГБ` : `${m.freeRamMb} МБ`;
                const usedGb = m.totalRamMb > 0 ? ((m.totalRamMb - m.freeRamMb) / 1024).toFixed(1) : '?';
                detail = `Загрузка: ${ramUsedPct}% (Свободно: ${freeStr}, Использовано: ${usedGb} ГБ) <span class="problem-server">[${m.server}]</span>`;
                icon = 'memory';
            } else if (alert.name.startsWith('Disk')) {
                const rawName = alert.name.replace('Disk ', '').replace('_Critical', '').trim();
                const diskName = rawName.endsWith(':') ? rawName : rawName + ':';
                const disk = (m.disks || []).find(d => (d.name || '').toUpperCase() === diskName.toUpperCase());
                title = `Диск ${diskName} Мало места`;
                const diskFreePct = disk && disk.sizeGb > 0 ? Math.round((disk.freeGb / disk.sizeGb) * 100) : null;
                detail = disk
                    ? `Свободно: ${disk.freeGb} ГБ из ${disk.sizeGb} ГБ${diskFreePct !== null ? ` (${diskFreePct}% свободно)` : ''} <span class="problem-server">[${m.server}]</span>`
                    : `Мало места на диске ${diskName} <span class="problem-server">[${m.server}]</span>`;
                icon = 'database';
            }

            if (title) {
                // Пересчитываем ключ ресурса для формирования корректного ID
                const rKey = alert.name.replace('_Critical', '').replace('_Warning', '').trim();
                const id = `res:${m.server}:${rKey}`;
                detectedIds.add(id);
                addOrUpdateProblem(data, {
                    id: id,
                    type: alert.isCrit ? 'error' : 'warning',
                    tag: tag,
                    title: title,
                    detail: detail,
                    icon: icon,
                    isCritical: alert.isCrit
                });
            }
        });
    });

    // 7.1 Ресурсы серверов WORK RESOURCES (RemoteApp)
    if (data.workResources) {
        data.workResources.forEach(m => {
            const activeArr = Array.isArray(m.activeAlerts) ? m.activeAlerts : (m.activeAlerts ? Object.values(m.activeAlerts) : []);
            const critArr = Array.isArray(m.criticalAlerts) ? m.criticalAlerts : (m.criticalAlerts ? Object.values(m.criticalAlerts) : []);

            const allAlertsFull = [
                ...critArr.map(a => ({ name: a, isCrit: true })),
                ...activeArr.map(a => ({ name: a, isCrit: false }))
            ];

            const dedupMap = new Map();
            allAlertsFull.forEach(a => {
                let resourceKey = a.name.replace('_Critical', '').replace('_Warning', '').trim();
                const existing = dedupMap.get(resourceKey);
                if (!existing || (a.isCrit && !existing.isCrit)) {
                    dedupMap.set(resourceKey, a);
                }
            });
            const allAlerts = Array.from(dedupMap.values());

            allAlerts.forEach(alert => {
                let title = '';
                let detail = '';
                let icon = 'dns';
                let tag = 'HARDWARE';

                if (alert.name === 'CPU_Critical' || alert.name === 'CPU') {
                    title = `Work Resource CPU: ${alert.isCrit ? 'Критическая нагрузка' : 'Высокая нагрузка'}`;
                    detail = `Загрузка > ${alert.isCrit ? (config.cpuCriticalThreshold || 95) : (config.cpuWarningThreshold || 90)}% <span class="problem-server">[${m.server}]</span>`;
                    icon = 'developer_board';
                } else if (alert.name === 'RAM_Critical' || alert.name === 'RAM') {
                    const ramUsedPct = m.totalRamMb > 0 ? Math.round((1.0 - m.freeRamMb / m.totalRamMb) * 100) : 0;
                    title = `Work Resource RAM: ${alert.isCrit ? 'Критическое использование' : 'Высокое использование'}`;
                    const freeStr = m.freeRamMb > 1024 ? `${(m.freeRamMb / 1024).toFixed(1)} ГБ` : `${m.freeRamMb} МБ`;
                    const usedGb = m.totalRamMb > 0 ? ((m.totalRamMb - m.freeRamMb) / 1024).toFixed(1) : '?';
                    detail = `Загрузка: ${ramUsedPct}% (Свободно: ${freeStr}, Использовано: ${usedGb} ГБ) <span class="problem-server">[${m.server}]</span>`;
                    icon = 'memory';
                } else if (alert.name.startsWith('Disk')) {
                    const rawName = alert.name.replace('Disk ', '').replace('_Critical', '').trim();
                    const diskName = rawName.endsWith(':') ? rawName : rawName + ':';
                    const disk = (m.disks || []).find(d => (d.name || '').toUpperCase() === diskName.toUpperCase());
                    title = `Work Resource Диск ${diskName} Мало места`;
                    const diskFreePct = disk && disk.sizeGb > 0 ? Math.round((disk.freeGb / disk.sizeGb) * 100) : null;
                    detail = disk
                        ? `Свободно: ${disk.freeGb} ГБ из ${disk.sizeGb} ГБ${diskFreePct !== null ? ` (${diskFreePct}% свободно)` : ''} <span class="problem-server">[${m.server}]</span>`
                        : `Мало места на диске ${diskName} <span class="problem-server">[${m.server}]</span>`;
                    icon = 'database';
                }

                if (title) {
                    const rKey = alert.name.replace('_Critical', '').replace('_Warning', '').trim();
                    const id = `wr_res:${m.server}:${rKey}`;
                    detectedIds.add(id);
                    addOrUpdateProblem(data, {
                        id: id,
                        type: alert.isCrit ? 'error' : 'warning',
                        tag: tag,
                        title: title,
                        detail: detail,
                        icon: icon,
                        isCritical: alert.isCrit
                    });
                }
            });
        });
    }

    // 7. Очистка разрешенных проблем (Explicit Resolve)
    // Оставляем проблему только если:
    // a) Она обнаружена в текущем цикле (есть в detectedIds)
    // b) Она НЕ была обнаружена, но мы НЕ получили данных для проверки её источника (частичное обновление)

    data.criticalProblems = data.criticalProblems.filter(p => {
        // Если проблема обнаружена в текущем пакете — оставляем
        if (detectedIds.has(p.id)) return true;

        // Если проблема НЕ обнаружена, проверяем, был ли в пакете ЕЁ ИСТОЧНИК
        // (чтобы не удалять алерты других кластеров при частичном обновлении)

        // 1. Блокировки и ошибки БД
        if (p.tag === 'LOCK_S' || p.tag === 'LOCK_J' || p.tag === 'DATABASE') {
            // Извлекаем сервер из ID (формат "lock:server:db" или "db_err:server:db")
            const parts = p.id.split(':');
            const server = parts[1];
            // Если в newData есть хоть одна база с этого сервера — значит, источник обновлен
            const sourceUpdated = newData.databases && newData.databases.some(d => d.server === server);
            if (sourceUpdated) return false; // Источник ответил, проблемы больше нет -> Удаляем
            return true; // Источник промолчал (таймаут/не вошел в пачку) -> Держим алерт
        }

        // 2. Службы и перезапуски
        if (p.tag === 'SERVICE' || p.tag === 'RESTART') {
            const parts = p.id.split(':');
            const server = parts[1];
            const sourceUpdated = newData.services && newData.services.some(s => s.server === server);
            if (sourceUpdated) return false;
            return true;
        }

        // 3. Ресурсы (CPU/RAM/Disk) и Порты
        if (p.tag === 'HARDWARE') {
            const parts = p.id.split(':'); // "res:server:alert", "port:server:port" или "wr_res:server:alert"
            const server = parts[1];
            const sourceUpdated = (newData.serverMetrics && newData.serverMetrics.some(m => m.server === server)) ||
                                  (newData.workResources && newData.workResources.some(m => m.server === server));
            if (sourceUpdated) return false;
            return true;
        }

        // 4. Кластеры
        if (p.tag === 'CLUSTER') {
            const host = p.id.split(':')[1];
            const sourceUpdated = newData.clusterStatus && newData.clusterStatus.hasOwnProperty(host);
            if (sourceUpdated) return false;
            return true;
        }

        // 5. Рабочие процессы
        if (p.tag === 'PROCESS') {
            const parts = p.id.split(':');
            const server = parts[1];
            const sourceUpdated = newData.processes && newData.processes.some(p => p.server === server);
            if (sourceUpdated) return false;
            return true;
        }

        return false; // По умолчанию удаляем
    });
}

function addOrUpdateProblem(data, problem) {
    const existing = data.criticalProblems.find(p => p.id === problem.id);
    if (existing) {
        existing.ttl = problem.ttl;
        existing.detail = problem.detail;
        existing.type = problem.type;
    } else {
        problem.time = new Date().toLocaleTimeString();
        data.criticalProblems.push(problem);

        // Отправка браузерного уведомления (если включено)
        sendBrowserNotification(problem.title, problem.detail.replace(/<[^>]*>?/gm, ''));

        // Добавляем в историю
        addToHistory({
            id: problem.id,
            title: problem.title,
            detail: problem.detail,
            tag: problem.tag,
            time: new Date().toLocaleString(),
            type: problem.type,
            icon: problem.icon
        });
    }
}

function addToHistory(item) {
    // Не дублируем одинаковые события подряд
    if (criticalHistory.length > 0 && criticalHistory[0].title === item.title && criticalHistory[0].detail === item.detail) {
        return;
    }

    criticalHistory.unshift(item);
    if (criticalHistory.length > 30) criticalHistory.pop(); // Храним 30 последних событий
    localStorage.setItem('onesmonitor_history', JSON.stringify(criticalHistory));
}

// Вынесем рендер статуса Zabbix в отдельную функцию
function renderZabbixStatus(data) {
    const box = $('zabbixJsonBox');
    const time = $('zabbixJsonTime');
    const hist = $('zabbixHistory');
    const sidebarTime = $('zabbixLastSend');

    if (box) {
        const raw = data.lastJson || 'Нет данных';
        try { box.textContent = JSON.stringify(JSON.parse(raw), null, 2); }
        catch { box.textContent = raw; }
    }
    if (time) time.textContent = data.lastTime || '—';

    // Рендерим историю
    if (hist && data.history) {
        hist.innerHTML = data.history.slice().reverse().map(h => {
            const t = h.timestamp || '—';  // уже строка HH:mm:ss с сервера
            const statusClass = (h.status || 'OK').toLowerCase();
            const size = h.sizeBytes ? ` (${fmtBytes(h.sizeBytes)})` : '';
            return `
                <div class="zabbix-history-item ${statusClass}">
                    <span class="zabbix-history-time">${t}</span>
                    <span class="zabbix-history-count">${h.count} метрик${size}</span>
                    <div class="zabbix-history-perf" style="opacity:0.6; font-size:0.75rem; display:flex; gap:8px">
                        <span>Цикл: ${h.duration ? h.duration.toFixed(1) + 'с' : '—'}</span>
                        ${h.sendDuration ? '<span>Отправка: ' + h.sendDuration.toFixed(1) + 'с</span>' : ''}
                    </div>
                    <span class="zabbix-history-status">${h.status}</span>
                </div>`;
        }).join('');
    }

    // Анимация индикатора в сайдбаре и в топбаре
    if (sidebarTime) {
        sidebarTime.textContent = data.lastTime || '—';

        const sizeSpan = $('zabbixLastSize');
        if (sizeSpan) {
            const sizeVal = data.lastSizeBytes || data.LastSizeBytes;
            if (sizeVal) {
                sizeSpan.textContent = fmtBytes(sizeVal);
                sizeSpan.style.display = 'inline-block';
            } else {
                sizeSpan.style.display = 'none';
            }
        }

        const perf = $('zabbixCycleTime');
        const addr = $('zabbixAddr');
        const panel = $('zabbixPanel');

        if (perf && data.duration) perf.textContent = data.duration.toFixed(1);
        
        const sendPerf = $('zabbixSendTime');
        if (sendPerf && data.sendDuration) sendPerf.textContent = data.sendDuration.toFixed(1);
        if (addr) {
            addr.textContent = data.agentAddress || data.AgentAddress || '—';
            addr.classList.remove('zabbix-ping-glow');
            void addr.offsetWidth;
            addr.classList.add('zabbix-ping-glow');
        }
        if (panel) {
            panel.classList.remove('zabbix-success-flash');
            void panel.offsetWidth;
            panel.classList.add('zabbix-success-flash');
        }

        sidebarTime.classList.remove('zabbix-strobe');
        void sidebarTime.offsetWidth; // Принудительная перерисовка (reflow)
        sidebarTime.classList.add('zabbix-strobe');
    }
}

// Обработчик UpdateZabbixStatus уже определен выше на строке 268. 
// Дублирующий блок удален для предотвращения двойного рендеринга и конфликтов.

connection.onclose(async (error) => {
    showConnectionBanner('Соединение потеряно. Переподключение...', 'error');
    console.log("SignalR Connection closed:", error);
    await start(); 
});

connection.onreconnecting(() => {
    showConnectionBanner('Переподключение к серверу...', 'warning');
});

connection.onreconnected(() => {
    hideConnectionBanner();
    showToast('Соединение восстановлено', 'success');
});

function showConnectionBanner(msg, type) {
    let banner = $('connectionBanner');
    if (!banner) {
        banner = document.createElement('div');
        banner.id = 'connectionBanner';
        banner.style.cssText = 'position:fixed;top:0;left:0;right:0;padding:8px 16px;text-align:center;z-index:99999;font-size:14px;font-weight:600;transition:all 0.3s;';
        document.body.prepend(banner);
    }
    banner.textContent = msg;
    banner.style.background = type === 'warning' ? '#f59e0b' : '#ef4444';
    banner.style.color = '#fff';
    banner.style.display = 'block';
}

function hideConnectionBanner() {
    const b = $('connectionBanner');
    if (b) b.style.display = 'none';
}

// ===== Вспомогательные функции: получение куки =====
function getCookie(name) {
    const value = `; ${document.cookie}`;
    const parts = value.split(`; ${name}=`);
    if (parts.length === 2) return parts.pop().split(';').shift();
}

// ===== Вспомогательные функции: нормализация PascalCase → camelCase =====
function norm(obj) {
    return deepNorm(obj);
}

function deepNorm(obj) {
    if (obj === null || obj === undefined || typeof obj !== 'object') return obj;
    if (Array.isArray(obj)) return obj.map(deepNorm);
    const out = {};
    for (const [k, v] of Object.entries(obj)) {
        const camelKey = k[0].toLowerCase() + k.slice(1);
        out[camelKey] = deepNorm(v);
    }
    return out;
}

// Умное слияние коллекций
function mergeCollections(oldArr, newArr, keyFn) {
    if (!newArr || newArr.length === 0) return oldArr;
    const map = new Map();
    // Сначала добавляем старые
    oldArr.forEach(item => map.set(keyFn(item), item));
    // Перекрываем новыми (обновляем существующие или добавляем новые)
    newArr.forEach(item => map.set(keyFn(item), item));
    return Array.from(map.values());
}

// ===== Вспомогательные функции: экранирование HTML =====
function esc(str) {
    if (!str) return '';
    const d = document.createElement('div');
    d.textContent = str;
    return d.innerHTML;
}

// ===== Вспомогательные функции: форматирование данных =====
function fmtBytes(bytes) {
    if (bytes < 0) return '—';
    if (!bytes || bytes === 0) return '0 Б';
    const k = 1024;
    const sizes = ['Б', 'КБ', 'МБ', 'ГБ', 'ТБ'];
    const i = Math.floor(Math.log(bytes) / Math.log(k));
    return parseFloat((bytes / Math.pow(k, i)).toFixed(i === 0 ? 0 : 1)) + ' ' + sizes[i];
}

function fmtTime(dateStr) {
    if (!dateStr) return '—';
    const date = new Date(dateStr);
    if (isNaN(date.getTime())) return '—';
    return date.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' });
}

function fmtDateTime(dateStr) {
    if (!dateStr) return '—';
    const date = new Date(dateStr);
    if (isNaN(date.getTime())) return '—';
    const day = String(date.getDate()).padStart(2, '0');
    const month = String(date.getMonth() + 1).padStart(2, '0');
    const year = date.getFullYear();
    const time = date.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' });
    return `${day}.${month}.${year} ${time}`;
}

// ===== Уведомления (Toasts) =====
function showToast(message, type = 'info') {
    const container = $('toastContainer');
    if (!container) return;

    const toast = document.createElement('div');
    toast.className = `toast ${type}`;
    const icon = type === 'success' ? 'check_circle' : (type === 'error' ? 'error' : 'info');
    toast.innerHTML = `<span class="material-symbols-sharp">${icon}</span><span>${esc(message)}</span>`;

    container.appendChild(toast);
    setTimeout(() => {
        toast.style.opacity = '0';
        toast.style.transform = 'translateX(20px)';
        setTimeout(() => toast.remove(), 300);
    }, 4000);
}

// ===== Браузерные уведомления (Notification API) =====
window.toggleBrowserNotifications = function () {
    if (!("Notification" in window)) {
        showToast('Ваш браузер не поддерживает уведомления', 'error');
        return;
    }

    const currentState = localStorage.getItem('notificationsEnabled') === 'true';

    if (currentState) {
        // Выключаем
        localStorage.setItem('notificationsEnabled', 'false');
        updateNotificationIcon();
        showToast('Браузерные уведомления отключены', 'info');
    } else if (Notification.permission === "granted") {
        // Разрешение уже есть — просто включаем
        localStorage.setItem('notificationsEnabled', 'true');
        updateNotificationIcon();
        showToast('Браузерные уведомления включены', 'success');
    } else {
        // Запрашиваем разрешение (работает даже если раньше было "denied" и пользователь сбросил запрет в настройках)
        Notification.requestPermission().then((permission) => {
            if (permission === "granted") {
                localStorage.setItem('notificationsEnabled', 'true');
                updateNotificationIcon();
                showToast('Браузерные уведомления включены', 'success');
            } else if (permission === "denied") {
                showToast('Уведомления заблокированы. Разрешите в настройках адресной строки браузера', 'error');
            } else {
                showToast('Разрешение не получено', 'warning');
            }
        });
    }
}

function updateNotificationIcon() {
    const btn = document.getElementById('notifyBtn');
    if (!btn) return;

    // Если включено юзером и есть разрешение браузера — зеленая
    if (localStorage.getItem('notificationsEnabled') === 'true' && Notification.permission === "granted") {
        btn.style.color = 'var(--success)';
        btn.style.borderColor = 'var(--success)';
        btn.title = "Браузерные уведомления включены";
    } else {
        btn.style.color = 'var(--text-muted)';
        btn.style.borderColor = 'var(--border)';
        btn.title = "Браузерные уведомления выключены";
    }
}

function sendBrowserNotification(title, body) {
    if (localStorage.getItem('notificationsEnabled') === 'true' && Notification.permission === "granted") {
        new Notification(title, {
            body: body,
            icon: '/img/alert.png' // Можно поменять на свою иконку, если есть. Браузер сам подставит дефолтную, если её нет.
        });
    }
}

// Инициализируем цвет кнопки при старте
updateNotificationIcon();

// ===== Управление (Actions) =====
async function callAction(url, method, body) {
    const sync = $('syncIndicator');
    if (sync) sync.style.display = 'flex';

    try {
        const res = await fetch(url, {
            method,
            headers: {
                'Content-Type': 'application/json',
                'X-CSRF-TOKEN': getCookie('XSRF-TOKEN')
            },
            body: body ? JSON.stringify(body) : null
        });

        const data = await res.json();
        if (res.ok) {
            showToast(data.message || 'Действие выполнено', 'success');
            return true;
        } else {
            showToast(data.message || 'Ошибка выполнения', 'error');
            return false;
        }
    } catch (e) {
        showToast(e.message, 'error');
        return false;
    } finally {
        if (sync) sync.style.display = 'none';
    }
}

// Потребно для спиннера на кнопках блокировки
window.toggleLock = async (server, dbName, type, val) => {
    // Находим кнопку по data-атрибутам (UI-01)
    const btnSelector = `button[data-server="${server}"][data-db="${dbName}"][data-lock-type="${type}"]`;
    const spinBtn = document.querySelector(btnSelector);
    
    const originalIcon = spinBtn ? spinBtn.innerHTML : null;
    if (spinBtn) {
        spinBtn.disabled = true;
        spinBtn.innerHTML = '<span class="material-symbols-sharp">progress_activity</span>';
    }
    try {
        await callAction('/api/databases/update-lock', 'POST', { server, databaseName: dbName, lockType: type, value: val });
    } finally {
        if (spinBtn) {
            spinBtn.disabled = false;
            spinBtn.innerHTML = originalIcon;
        }
    }
};

window.controlService = async (server, serviceName, action) => {
    if (!confirm(`Вы уверены, что хотите ${action === 'start' ? 'запустить' : (action === 'stop' ? 'остановить' : 'перезапустить')} службу ${serviceName}?`)) return;
    await callAction('/api/services/control', 'POST', { server, serviceName, action });
};

window.kickSession = async (server, ibId, sessId) => {
    if (!confirm('Завершить этот сеанс?')) return;
    await callAction(`/api/sessions/${server}/${ibId}/${sessId}`, 'DELETE');
};

window.killProcess = async (server, pid) => {
    if (!confirm(`Вы действительно хотите принудительно завершить процесс с PID ${pid} на сервере ${server}?`)) return;
    await callAction(`/api/processes/${server}/${pid}`, 'DELETE');
};

window.manageService = async (server, serviceName, action) => {
    const labels = { start: 'Запустить', stop: 'Остановить', restart: 'Перезапустить' };
    const svcLabel = serviceName === 'ras' ? 'RAS' : (serviceName === 'monitor' ? 'OneSMonitor' : serviceName);
    if (!confirm(`Вы уверены, что хотите ${labels[action].toLowerCase()} службу ${svcLabel}?`)) return;
    
    // Для OneSMonitor мы можем использовать тот же API, передавая хост и имя службы
    // Если serviceName 'monitor', мы должны взять реальное имя службы и хост из allData.appService
    let targetServer = server;
    let targetSvc = serviceName;
    
    if (serviceName === 'monitor') {
        const info = allData.appService;
        if (!info) { showToast('Данные службы OneSMonitor еще не получены', 'error'); return; }
        targetServer = info.server;
        targetSvc = info.serviceName;
    }
    
    await callAction('/api/services/control', 'POST', { server: targetServer, serviceName: targetSvc, action });
};

// ===== Избранное (Pinned) =====
window.togglePin = (id) => {
    const idx = pinnedItems.indexOf(id);
    if (idx > -1) pinnedItems.splice(idx, 1);
    else pinnedItems.push(id);
    localStorage.setItem('pinnedItems', JSON.stringify(pinnedItems));
    renderAll();
};

// ===== Экспорт в CSV =====
function exportTable(type, filteredOnly) {
    let data = [];
    let filename = `onesmonitor_${type}_${new Date().toISOString().slice(0, 10)}.csv`;
    let headers = [];

    if (type === 'databases') {
        data = allData.databases;
        if (filteredOnly) {
            data = data.filter(db => {
                const search = (db.name + db.server + (db.environment || 'PROD')).toLowerCase();
                const matchesSearch = !searchQuery || search.includes(searchQuery.toLowerCase());
                const matchesEnv = activeEnv === 'ALL' || (db.environment || 'PROD') === activeEnv;
                const matchesStatus = activeStatus === 'ALL' ||
                    (activeStatus === 'OK' && db.status === 1) ||
                    (activeStatus === 'ERROR' && db.status !== 1);
                return matchesSearch && matchesEnv && matchesStatus;
            });
        }
        headers = ['Name', 'Server', 'Environment', 'Status', 'Message', 'Sessions', 'Connections'];
        data = data.map(db => [db.name, db.server, db.environment || 'PROD', db.status === 1 ? 'OK' : 'Error', db.message, db.sessionCount, db.connectionCount]);
    } else if (type === 'services') {
        const sourceData = filteredOnly ? getFiltered().services : allData.services;
        data = sourceData.map(s => ([
            s.server, s.serviceName, s.displayName, s.status, s.state
        ]));
        headers = ['Server', 'ServiceName', 'DisplayName', 'Status', 'State'];
    } else if (type === 'processes') {
        data = allData.processes;
        if (filteredOnly) {
            data = data.filter(p => {
                const search = ((p.clusterName || '') + p.server + p.pid + p.host).toLowerCase();
                const matchesSearch = !searchQuery || search.includes(searchQuery.toLowerCase());
                const matchesEnv = activeEnv === 'ALL' || (p.environment || 'PROD') === activeEnv;
                return matchesSearch && matchesEnv;
            });
        }
        headers = ['Cluster', 'Server', 'Host', 'PID', 'Connections', 'MemoryCurrent', 'Status'];
        data = data.map(p => [p.clusterName, p.server, p.host, p.pid, p.connections, p.memoryCurrent, p.running]);
    } else if (type === 'sessions') {
        data = allData.sessions;
        if (filteredOnly) {
            data = data.filter(s => {
                const search = (s.userName + s.infoBaseName + s.host + s.appId).toLowerCase();
                const matchesSearch = !searchQuery || search.includes(searchQuery.toLowerCase());
                const matchesDb = sessionActiveDb === 'ALL' || s.infoBaseName === sessionActiveDb;
                return matchesSearch && matchesDb;
            });
        }
        headers = ['InfoBase', 'Server', 'User', 'App', 'Host', 'StartedAt', 'LastActive', 'Memory'];
        data = data.map(s => [s.infoBaseName, s.server, s.userName, s.appId, s.host, s.startedAt, s.lastActiveAt, s.memoryCurrent]);
    }

    const csvContent = [
        headers.join(';'),
        ...data.map(row => row.map(cell => `"${(cell || '').toString().replace(/"/g, '""')}"`).join(';'))
    ].join('\n');

    downloadCsv(csvContent, filename);
}

function downloadCsv(content, filename) {
    const blob = new Blob(['\uFEFF' + content], { type: 'text/csv;charset=utf-8;' });
    const link = document.createElement("a");
    const url = URL.createObjectURL(blob);
    link.setAttribute("href", url);
    link.setAttribute("download", filename);
    link.style.visibility = 'hidden';
    document.body.appendChild(link);
    link.click();
    document.body.removeChild(link);
}

// ===== Управление размером колонок (Resizable Columns) =====
function initResizableColumns() {
    const tables = document.querySelectorAll('.data-table');
    tables.forEach(table => {
        const row = table.querySelector('thead tr');
        const cols = row ? row.children : [];
        if (!cols) return;

        for (let i = 0; i < cols.length; i++) {
            if (cols[i].querySelector('.resizer')) continue; // Защита от дубликатов
            const resizer = document.createElement('div');
            resizer.classList.add('resizer');
            cols[i].appendChild(resizer);
            createResizableColumn(cols[i], resizer);

            // Восстановление сохраненной ширины (с версионированным ключом)
            const tableId = table.id || 'tbl';
            const colKey = cols[i].dataset.sort || i;
            const lsKey = storageKey(`colWidth_${tableId}_${colKey}`);
            const savedWidth = localStorage.getItem(lsKey);
            if (savedWidth) {
                cols[i].style.width = savedWidth;
                cols[i].style.maxWidth = savedWidth;
                cols[i].style.minWidth = savedWidth;
            }
        }
    });
}

function createResizableColumn(col, resizer) {
    let x = 0;
    let w = 0;

    const tableId = col.closest('table')?.id || 'tbl';
    const colKey = col.dataset.sort || Array.from(col.parentNode.children).indexOf(col);
    const lsKey = storageKey(`colWidth_${tableId}_${colKey}`);

    const onMouseDown = function (e) {
        x = e.clientX;
        const width = window.getComputedStyle(col).width;
        w = parseInt(width, 10);

        document.addEventListener('mousemove', onMouseMove);
        document.addEventListener('mouseup', onMouseUp);
        resizer.classList.add('resizing');
        col.closest('table').classList.add('resizing');
    };

    const onMouseMove = function (e) {
        const dx = e.clientX - x;
        col.style.width = `${w + dx}px`;
        col.style.maxWidth = `${w + dx}px`;
        col.style.minWidth = `${w + dx}px`;
    };

    const onMouseUp = function () {
        document.removeEventListener('mousemove', onMouseMove);
        document.removeEventListener('mouseup', onMouseUp);
        resizer.classList.remove('resizing');
        col.closest('table').classList.remove('resizing');

        localStorage.setItem(lsKey, col.style.width);
    };

    resizer.addEventListener('mousedown', onMouseDown);
}

const APP_NAMES = {
    '1CV8': 'Толстый клиент',
    '1CV8C': 'Тонкий клиент',
    'WebClient': 'Веб-клиент',
    'Designer': 'Конфигуратор',
    'COMConnection': 'COM-соединение',
    'BackgroundJob': 'Фоновое задание',
    'WSConnection': 'Веб-сервис',
    'HTTPServiceConnection': 'HTTP-сервис',
    'SrvrConsole': 'Консоль сервера',
    'COMConsole': 'COM-консоль'
};

function fmtApp(appId) {
    if (!appId) return '—';
    return APP_NAMES[appId] || appId;
}

// ===== Фильтрация данных =====
let activeTab = 'overview';
let activeEnv = 'ALL';
let activeStatus = 'ALL';
let searchQuery = '';
let sessionActiveDb = 'ALL';
function getFiltered() {
    let {
        databases = [],
        services = [],
        processes = [],
        sessions = [],
        licenses = []
    } = allData;

    // Фильтр по окружению (PROD/DEV)
    // Сначала фильтрация по правам доступа (RBAC)
    databases = databases.filter(d => isEnvAllowed(d.environment) && isServerAllowed(d.server));
    services = services.filter(s => isEnvAllowed(s.environment) && isServerAllowed(s.server));
    processes = processes.filter(p => isEnvAllowed(p.environment) && isServerAllowed(p.server));
    sessions = sessions.filter(s => isEnvAllowed(s.environment) && isServerAllowed(s.server));
    licenses = licenses.filter(l => isEnvAllowed(l.environment));

    // Теперь фильтрация по UI-переключателю (PROD/DEV)
    if (activeEnv !== 'ALL') {
        databases = databases.filter(d => (d.environment || 'PROD') === activeEnv);
        services = services.filter(s => (s.environment || 'PROD') === activeEnv);
        processes = processes.filter(p => (p.environment || 'PROD') === activeEnv);
        sessions = sessions.filter(s => (s.environment || 'PROD') === activeEnv);
        licenses = licenses.filter(l => (l.environment || 'PROD') === activeEnv);
    }

    // Предварительный расчёт поля _bytes для сортировки памяти процессов
    (processes || []).forEach(p => {
        try {
            if (!p) return;
            let memValBytes = p.memoryCurrent || p.memorySize || 0;
            if (memValBytes > 0 && memValBytes < 100000000) memValBytes *= 1024;
            p._bytes = memValBytes;
        } catch (e) { console.error(e); }
    });

    // Фильтр по базе данных (для сессий)
    if (sessionActiveDb !== 'ALL') {
        sessions = sessions.filter(s => (s.infoBaseName || '').toLowerCase() === sessionActiveDb.toLowerCase());
    }

    // Фильтр по статусу (OK/ERROR)
    if (activeStatus === 'OK') {
        databases = databases.filter(d => (d.status ?? 0) === 1);
        services = services.filter(s => (s.status ?? 0) === 1);
        processes = processes.filter(p => !((p.running || 'yes') !== 'yes' || p.isEnable === false) || (p.failCount || 0) < 10);
    } else if (activeStatus === 'ERROR') {
        databases = databases.filter(d => (d.status ?? 0) === 0);
        services = services.filter(s => (s.status ?? 0) === 0);
        processes = processes.filter(p => ((p.running || 'yes') !== 'yes' || p.isEnable === false) && (p.failCount || 0) >= 10);
    }

    // Поиск по строке
    if (searchQuery) {
        const q = searchQuery.toLowerCase();
        databases = databases.filter(d =>
            (d.name || '').toLowerCase().includes(q) ||
            (d.server || '').toLowerCase().includes(q));
        services = services.filter(s =>
            (s.server || '').toLowerCase().includes(q) ||
            (s.displayName || '').toLowerCase().includes(q));
        processes = processes.filter(p =>
            (p.server || '').toLowerCase().includes(q) ||
            (p.host || '').toLowerCase().includes(q) ||
            (p.pid || '').toString().includes(q));
        sessions = sessions.filter(s =>
            (s.infoBaseName || '').toLowerCase().includes(q) ||
            (s.userName || '').toLowerCase().includes(q) ||
            (s.host || '').toLowerCase().includes(q) ||
            (s.appId || '').toLowerCase().includes(q));
        allData.rasServices = (allData.rasServices || []).filter(s =>
            (s.server || '').toLowerCase().includes(q) ||
            (s.port || '').toString().includes(q) ||
            (s.clusterName || '').toLowerCase().includes(q));
    }

    // Фильтр по колонкам (мини-фильтры)
    if (window.colFilters && window.colFilters[activeTab]) {
        const filters = window.colFilters[activeTab];
        const applyColFilters = (arr) => {
            return arr.filter(item => {
                for (const kb of Object.keys(filters)) {
                    if (!filters[kb]) continue;
                    const val = String(item[kb] || '').toLowerCase();
                    if (!val.includes(filters[kb])) return false;
                }
                return true;
            });
        };

        if (activeTab === 'databases') databases = applyColFilters(databases);
        if (activeTab === 'services') services = applyColFilters(services);
        if (activeTab === 'processes') processes = applyColFilters(processes);
        if (activeTab === 'sessions') sessions = applyColFilters(sessions);
        if (activeTab === 'licenses') licenses = applyColFilters(licenses);
        if (activeTab === 'ras') allData.rasServices = applyColFilters(allData.rasServices || []);
    }

    // ── Расчет аномальных сессий на одного пользователя ──
    const userSessMap = {}; // { ibName: { userName: count } }
    (allData.sessions || []).forEach(s => {
        const ib = (s.infoBaseName || '').toLowerCase();
        const user = (s.userName || '').toLowerCase();
        if (ib && user) {
            if (!userSessMap[ib]) userSessMap[ib] = {};
            userSessMap[ib][user] = (userSessMap[ib][user] || 0) + 1;
        }
    });

    // ── Обогащение объектов вычисляемыми sort-полями (всегда нужно для сортировки внутри групп) ──
    if (activeTab === 'sessions') {
        const now = new Date();
        sessions.forEach(s => {
            const diffHrs = s.lastActiveAt ? (now - new Date(s.lastActiveAt)) / 3600000 : 0;
            s._statusSort = diffHrs > 2 ? 1 : 0;            // 0=Активен, 1=Спит
            s._memSort = s.memoryCurrent || s.dbMsBytesAll || 0;
        });
    }

    if (activeTab === 'databases') {
        databases.forEach(db => {
            const sDeny = (db.sessionsDeny || '').toLowerCase() === 'on' ? 1 : 0;
            const jDeny = (db.scheduledJobsDeny || '').toLowerCase() === 'on' ? 1 : 0;
            db._locksSort = sDeny + jDeny;   // 0=нет, 1=одна, 2=обе блокировки

            // Находим макс. сессий на юзера для этой базы
            const ibKey = (db.name || '').toLowerCase();
            const counts = userSessMap[ibKey] || (db.infoBaseId ? userSessMap[db.infoBaseId.toLowerCase()] : null) || {};
            db._maxUserSessions = Math.max(0, ...Object.values(counts));
        });
    }

    if (activeTab === 'processes') {
        processes.forEach(p => {
            p._memSort = p._bytes || p.memoryCurrent || 0;
            p._runningSort = (p.running || 'yes') === 'yes' ? 0 : 1;  // 0=работает, 1=сбой
            p._enableSort = p.isEnable !== false ? 0 : 1;            // 0=включен, 1=выключен
        });
    }

    // Сортировка по нажатой колонке
    if (sortConfig.key && sortConfig.tab === activeTab) {
        const key = sortConfig.key;
        const dir = sortConfig.direction === 'asc' ? 1 : -1;

        // ── Маппинг column data-sort → реального поля объекта ──
        const keyMap = {
            sessions: { status: '_statusSort', memoryCurrent: '_memSort' },
            databases: { locks: '_locksSort' },
            processes: { memoryCurrent: '_memSort', running: '_runningSort', isEnable: '_enableSort' }
        };
        const resolvedKey = (keyMap[activeTab] && keyMap[activeTab][key]) || key;

        window.sortFn = (a, b) => {
            let valA = a[resolvedKey];
            let valB = b[resolvedKey];

            // Элементы с null/undefined — в конец списка
            if (valA === null || valA === undefined) return 1;
            if (valB === null || valB === undefined) return -1;

            // Числовое сравнение
            if (typeof valA === 'number' && typeof valB === 'number') {
                return (valA - valB) * dir;
            }

            // Строковое (в т.ч. ISO даты — сортируются лексикографически корректно)
            const sA = String(valA).toLowerCase();
            const sB = String(valB).toLowerCase();
            if (sA < sB) return -dir;
            if (sA > sB) return dir;
            return 0;
        };

        if (activeTab === 'databases') databases.sort(window.sortFn);
        if (activeTab === 'services') services.sort(window.sortFn);
        if (activeTab === 'processes') processes.sort(window.sortFn);
        if (activeTab === 'sessions') sessions.sort(window.sortFn);
        if (activeTab === 'licenses') licenses.sort(window.sortFn);
        if (activeTab === 'ras') (allData.rasServices || []).sort(window.sortFn);
    } else {
        // Сортировка по умолчанию: сначала ошибки
        const errSort = (a, b) => {
            // Статус 0 или 'Stopped' или failCount >= 10 обычно означает ошибку
            const isErrA = (a.status !== undefined && a.status === 0) || (a.failCount >= 10);
            const isErrB = (b.status !== undefined && b.status === 0) || (b.failCount >= 10);
            if (isErrA && !isErrB) return -1;
            if (!isErrA && isErrB) return 1;
            return 0;
        };
        if (activeTab === 'databases') databases.sort(errSort);
        else if (activeTab === 'services') services.sort(errSort);
        else if (activeTab === 'processes') processes.sort(errSort);
    }

    // Обновление фильтра баз данных (Sessions Tab)
    updateSessionDbFilter(allData.databases || []);

    return {
        databases, services, processes, sessions, licenses,
        criticalProblems: allData.criticalProblems,
        serverMetrics: allData.serverMetrics,
        zabbixHost: allData.zabbixHost,
        zabbixServer: allData.zabbixServer,
        lastZabbixTime: allData.lastZabbixTime,
        zabbixInterval: allData.zabbixInterval,
        rasServices: allData.rasServices || []
    };
}

// ===== Сортировка: вспомогательные функции =====

// Кешируем текстовый label заголовка в data-label, чтобы FA-иконки не накапливались
// в textContent при каждом ре-рендере th.innerHTML
function getSortLabel(th) {
    if (!th.dataset.label) {
        // Первый вызов — читаем raw textContent, стриппим всё не-печатное
        th.dataset.label = th.textContent.replace(/[\uF000-\uFFFF↑↓↕\s]+$/, '').trim();
    }
    return th.dataset.label;
}

// Обновить иконку заголовка (вызывается из каждого renderXxx)
function updateSortHeaders(table) {
    if (!table) return;
    table.querySelectorAll('th[data-sort]').forEach(th => {
        const key = th.dataset.sort;
        const label = getSortLabel(th);

        const filterVal = (window.colFilters && window.colFilters[activeTab] && window.colFilters[activeTab][key]) || '';

        th.innerHTML = `
            <div style="display:flex; justify-content:space-between; align-items:center;">
                <span>${label}</span>
                ${getSortIcon(key)}
            </div>
            <input type="text" class="col-filter-input" data-col="${key}" placeholder="Фильтр..." value="${filterVal}" onclick="event.stopPropagation()">
        `;
    });
}

// ===== Обработка кликов по заголовкам =====
function handleHeaderClick(e) {
    const th = e.target.closest('th');
    if (!th || !th.classList.contains('sortable')) return;

    const key = th.dataset.sort;
    if (!key) return;

    console.log(`[Sort] Clicked header: ${key} on tab: ${activeTab}. Current direction: ${sortConfig.direction}`);

    if (sortConfig.key === key && sortConfig.tab === activeTab) {
        if (sortConfig.direction === 'asc') {
            sortConfig.direction = 'desc';
        } else {
            sortConfig.key = null; // Сброс сортировки
            sortConfig.direction = 'asc';
        }
    } else {
        sortConfig.key = key;
        sortConfig.direction = 'asc';
        sortConfig.tab = activeTab;
    }

    renderAll();
}

function getSortIcon(key) {
    if (sortConfig.tab !== activeTab || sortConfig.key !== key) {
        return '<span class="material-symbols-sharp sort-icon-muted">unfold_more</span>';
    }
    return sortConfig.direction === 'asc'
        ? '<span class="material-symbols-sharp sort-icon-active">arrow_drop_up</span>'
        : '<span class="material-symbols-sharp sort-icon-active">arrow_drop_down</span>';
}

// ===== Вспомогательная функция группировки =====
function groupBy(array, key) {
    if (!key) return null;
    return array.reduce((groups, item) => {
        const val = item[key] || 'Неизвестно';
        if (!groups[val]) groups[val] = [];
        groups[val].push(item);
        return groups;
    }, {});
}

// ===== Отрисовка интерфейса =====
function renderAll() {
    try {
        const data = getFiltered();
        updateStats(data);
        updateBadges(data);
        updateTableActions();
        
        // Обновляем счетчик RAS
        setBadge('badgeRas', (data.rasServices ? data.rasServices.length : 0));

        const sync = $('syncIndicator');
        if (sync) {
            setTimeout(() => { sync.style.display = 'none'; }, 1000);
        }

        // Всегда обновляем Обзор в фоне, чтобы лента событий была актуальной
        renderOverview(data);

        const renderers = {
            overview: () => { /* Уже вызвано выше */ },
            servers: () => renderServers(data),
            databases: () => renderDatabases(data),
            services: () => renderServices(data),
            processes: () => renderProcesses(data),
            sessions: () => renderSessions(data),
            licenses: () => renderLicenses(data),
            licenceservers: () => renderLicenceServers(data),
            ras: () => renderRasServices(data),
            monitor: () => renderMonitor(data),
            zabbix: () => { /* Обрабатывается слушателями SignalR */ },
            workresources: () => renderWorkResources(allData.workResources || [])
        };

        if (activeTab !== 'overview') {
            (renderers[activeTab] || (() => { }))();
        }
        initResizableColumns();
        applyActionButtons(); // RBAC: скрываем кнопки после рендера
    } catch (e) {
        console.error("[UI] Error in renderAll:", e);
    }
}

// ===== Обновление карточек статистики (Overview) =====
function updateStats(data) {
    // [ПОДГОТОВКА] Предварительный расчет аномалий сессий для баз и пользователей
    const userSessionCountsMap = {}; // key: "user|base", val: count
    data.sessions.forEach(s => {
        const key = `${s.userName}|${s.infoBaseName}`;
        userSessionCountsMap[key] = (userSessionCountsMap[key] || 0) + 1;
    });

    // Обогащаем сессии информацией об их "массовости"
    data.sessions.forEach(s => {
        s._sessionCount = userSessionCountsMap[`${s.userName}|${s.infoBaseName}`] || 1;
    });

    // Обогащаем базы информацией о пользователях-аномалиях
    data.databases.forEach(db => {
        const dbSessions = data.sessions.filter(s => (s.infoBaseName || '').toLowerCase() === (db.name || '').toLowerCase());
        const userCounts = {};
        dbSessions.forEach(s => {
            userCounts[s.userName] = (userCounts[s.userName] || 0) + 1;
        });

        const highLoadUsers = Object.entries(userCounts)
            .filter(([_, count]) => count > 5)
            .sort((a, b) => b[1] - a[1]);

        if (highLoadUsers.length > 0) {
            db._sessionAnomaly = "Аномальное количество сессий на пользователя:\n" +
                highLoadUsers.map(([u, c]) => `• ${u}: ${c}`).join('\n');
        } else {
            db._sessionAnomaly = null;
        }
    });

    const errorDbsCount = data.databases.filter(d => (d.status ?? 0) === 0).length;
    const errorSvcsCount = data.services.filter(s => (s.status ?? 0) === 0).length;
    const errorProcsCount = data.processes.filter(p => ((p.running || 'yes') !== 'yes' || p.isEnable === false) && (p.failCount || 0) >= 10).length;

    // Новое: учитываем ВСЕ активные проблемы (ресурсы, блокировки и т.д.)
    const activeProblemsCount = (data.criticalProblems || []).length;

    const totalDbs = data.databases.length;
    const totalSvcs = data.services.length;
    const serversCount = new Set(data.databases.map(d => (d.server || '').split(':')[0])).size;
    const sessionsCount = data.sessions.length;

    // Расчет индекса здоровья (Health Score) — Взвешенная формула
    let health = 100;

    // 1. Ошибки баз (вес 40%)
    if (totalDbs > 0) {
        const dbPenalty = (errorDbsCount / totalDbs) * 40;
        health -= dbPenalty;
    }

    // 2. Ошибки служб 1С (вес 30%)
    if (totalSvcs > 0) {
        const svcPenalty = (errorSvcsCount / totalSvcs) * 30;
        health -= svcPenalty;
    }

    // 3. Активные проблемы и алерты (вес 30%)
    // Считаем вклад каждой проблемы как 5% от здоровья, но не более 30% суммарно
    if (activeProblemsCount > 0) {
        const issuesPenalty = Math.min(activeProblemsCount * 5, 30);
        health -= issuesPenalty;
    }

    // Гарантируем, что здоровье не 100%, если есть хоть одна зафиксированная проблема
    if (activeProblemsCount > 0 && health > 98) health = 98;

    health = Math.max(0, Math.round(health));

    // Обновление Health Hero
    updateHealthUI(health);

    // Обновление метрик Hero
    animateValue('totalServers', serversCount);
    animateValue('totalServices', totalSvcs);
    animateValue('totalDbs', totalDbs);

    // Серверы лицензирования: считаем уникальные машины (хосты)
    const licenceServersList = data.licenceServers;
    const hasExplicitList = Array.isArray(licenceServersList) && licenceServersList.length > 0;
    let licenceServersCount;
    if (hasExplicitList) {
        licenceServersCount = licenceServersList.length;
    } else {
        const licenceSvcs = data.services.filter(s => isLicenceService(s));
        licenceServersCount = new Set(licenceSvcs.map(s => (s.server || '').split(':')[0]).filter(Boolean)).size;
    }

    animateValue('totalLicenses', licenceServersCount);
    animateValue('totalSessions', sessionsCount);

    // Обновление текста статуса
    const statusText = $('healthStatusText');
    const detailText = $('healthDetailText');
    if (statusText && detailText) {
        const totalAlerts = activeProblemsCount;

        if (health === 100 && totalAlerts === 0) {
            statusText.textContent = "Система стабильна";
            statusText.style.color = "var(--success)";
            detailText.innerHTML = "Все компоненты мониторинга работают без ошибок.";
        } else if (health > 80) {
            statusText.textContent = "Есть замечания";
            statusText.style.color = "var(--warning)";
            detailText.innerHTML = `Обнаружено <strong style="color:var(--warning);font-size:1.1em">${totalAlerts}</strong> активных инцидентов. Требуется внимание.`;
        } else {
            statusText.textContent = "Критическое состояние";
            statusText.style.color = "var(--error)";
            detailText.innerHTML = `Зафиксировано <strong style="color:var(--error);font-size:1.25em;font-weight:900;letter-spacing:0.03em">${totalAlerts}</strong> проблем. Необходимы срочные действия!`;
        }
    }
}

function updateHealthUI(score) {
    const valEl = $('healthValue');
    const circle = $('healthCircle');
    if (!valEl || !circle) return;

    animateValue('healthValue', score);

    // SVG Circle Animation (stroke-dasharray: 283)
    const offset = 283 - (283 * score / 100);
    circle.style.strokeDashoffset = offset;

    // Плавная смена цвета индикатора health score
    if (score > 80) circle.style.stroke = "var(--success)";
    else if (score > 50) circle.style.stroke = "var(--warning)";
    else circle.style.stroke = "var(--error)";
}

function animateValue(id, value) {
    const el = $(id);
    if (!el) return;
    const start = parseInt(el.textContent) || 0;
    if (start === value) return;

    const duration = 800;
    const startTime = performance.now();

    function update(now) {
        const progress = Math.min((now - startTime) / duration, 1);
        const current = Math.floor(progress * (value - start) + start);
        el.textContent = current;
        if (progress < 1) requestAnimationFrame(update);
    }
    requestAnimationFrame(update);
}

function updateBadges(data) {
    if (!data.databases) return;
    const servers = new Set([
        ...data.databases.map(d => (d.server || '').split(':')[0]),
        ...(allData.serverMetrics || []).map(m => (m.server || '').split(':')[0])
    ]);
    setBadge('badgeServers', servers.size);
    setBadge('badgeDatabases', data.databases.length);
    setBadge('badgeServices', (data.services || []).length);
    setBadge('badgeProcesses', (data.processes || []).length);
    setBadge('badgeSessions', (data.sessions || []).length);

    // Обновление счетчика серверов лицензирования в сайдбаре (уникальные машины)
    const licenceServersList = data.licenceServers;
    const hasExplicitList = Array.isArray(licenceServersList) && licenceServersList.length > 0;
    let uniqueLicenceHosts;
    if (hasExplicitList) {
        uniqueLicenceHosts = licenceServersList.length;
    } else {
        const licenceSvcsForBadge = (data.services || []).filter(s => isLicenceService(s));
        uniqueLicenceHosts = new Set(licenceSvcsForBadge.map(s => (s.server || '').split(':')[0]).filter(Boolean)).size;
    }
    const badgeLicServers = $('badgeLicenceServers');
    if (badgeLicServers) {
        badgeLicServers.textContent = uniqueLicenceHosts;
        badgeLicServers.classList.remove('nav-badge-hidden');
        badgeLicServers.style.display = uniqueLicenceHosts > 0 ? 'block' : 'none';
    }

    const licTotal = (allData.licenses || []).reduce((s, l) => s + (l.count || 0), 0);
    const badgeLic = $('badgeLicenses');
    if (badgeLic) {
        badgeLic.textContent = licTotal;
        badgeLic.classList.remove('nav-badge-hidden');
        badgeLic.style.display = licTotal > 0 ? '' : 'none';
    }

    // Счетчик Work Resources (количество машин)
    const wrData = allData.workResources || [];
    const wrOnline = wrData.filter(m => m.isOnline).length;
    const wrTotal = wrData.length;
    const badgeWr = $('badgeWorkresources');
    if (badgeWr) {
        badgeWr.textContent = wrTotal > 0 ? `${wrOnline}` : '0';
        badgeWr.classList.remove('nav-badge-hidden');
        badgeWr.style.display = wrTotal > 0 ? 'block' : 'none';
    }

    // Суммарный счетчик проблем для вкладки "Обзор"
    const totalProblems = (data.criticalProblems || []).length;

    const badgeOverview = $('badgeOverview');
    if (badgeOverview) {
        badgeOverview.textContent = totalProblems;
        badgeOverview.classList.remove('nav-badge-hidden');
        badgeOverview.style.display = totalProblems > 0 ? 'block' : 'none';
    }
}

/**
 * Устанавливает значение бейджа и убирает класс скрытия.
 * @param {string} id - ID элемента бейджа
 * @param {number} value - значение счётчика
 */
function setBadge(id, value) {
    const el = $(id);
    if (!el) return;
    el.textContent = value;
    el.classList.remove('nav-badge-hidden');
    el.style.display = value > 0 ? 'block' : 'none';
}

// ===== Отрисовка: Обзор (Unified Feed) =====
function renderOverview(data) {
    const feed = $('unifiedEventsFeed');
    if (!feed) return;

    const problems = [];

    const zConfig = data.zabbixConfig || {};
    const isMetricEnabled = (group, env) => {
        const g = zConfig.metrics?.[group];
        if (!g) return true;
        if (g.enabled === false) return false;
        if (!env || !g.environments || g.environments.length === 0) return true;
        return g.environments.map(e => e.toUpperCase()).includes(env.toUpperCase());
    };

    // 1. Все персистентные проблемы (из analyzeCriticalProblems)
    (data.criticalProblems || []).forEach(p => {
        problems.push(p);
    });

    // Рендер фида
    const problemsCount = $('problemsCount');
    const updateTimeEl = $('lastUpdateTime');
    if (updateTimeEl) updateTimeEl.textContent = `Обновлено: ${new Date().toLocaleTimeString()}`;

    // Рендер активных проблем
    if (problems.length === 0) {
        feed.innerHTML = `
            <div class="feed-empty-state">
                <div class="pulse-icon"><span class="material-symbols-sharp">shield_check</span></div>
                <h4>Все системы в норме</h4>
                <p>На данный момент критических проблем не зафиксировано.</p>
            </div>`;
        if (problemsCount) problemsCount.style.display = 'none';
    } else {
        // Критические — наверх
        const sortedProblems = [...problems].sort((a, b) => {
            const pa = (a.isCritical ? 2 : 0) + (a.type === 'error' ? 1 : 0);
            const pb = (b.isCritical ? 2 : 0) + (b.type === 'error' ? 1 : 0);
            return pb - pa;
        });
        if (problemsCount) {
            problemsCount.textContent = sortedProblems.length;
            problemsCount.style.display = 'inline-block';
        }
        feed.innerHTML = sortedProblems.map(p => renderEventItem(p)).join('');
    }

    // Рендер истории
    const historyFeed = $('criticalHistoryFeed');
    const historyCountEl = $('historyCount');
    if (historyFeed) {
        if (criticalHistory.length === 0) {
            historyFeed.innerHTML = `
                <div class="feed-empty-state history-empty">
                    <span class="material-symbols-sharp">info</span>
                    <p>История пуста</p>
                </div>`;
            if (historyCountEl) historyCountEl.style.display = 'none';
        } else {
            // Показываем 30 последних из истории
            historyFeed.innerHTML = criticalHistory.slice(0, 30).map(p => renderEventItem(p, true)).join('');
            if (historyCountEl) {
                historyCountEl.textContent = Math.min(criticalHistory.length, 30);
                historyCountEl.style.display = 'inline-block';
            }
        }
    }

    // Вызываем рендер аналитики
    renderAnalytics(data);
}

function renderAnalytics(data) {
    const rphostBox = $('rphostHeatmap');
    const topBasesBox = $('topBasesList');

    if (rphostBox) {
        const rphosts = (data.processes || [])
            .filter(p => !p.processName || p.processName.toLowerCase() === 'rphost')
            .filter(p => p.environment === 'PROD')
            .sort((a, b) => (b.memoryCurrent || b.memorySize || 0) - (a.memoryCurrent || a.memorySize || 0))
            .slice(0, 10);

        if (rphosts.length === 0) {
            rphostBox.innerHTML = '<div class="feed-empty-state"><p>Нет данных rphost</p></div>';
        } else {
            const normalized = rphosts.map(p => {
                let bytes = p.memoryCurrent || p.memorySize || 0;
                if (bytes > 0 && bytes < 100000000) bytes *= 1024; // Эвристика: если < 100МБ, скорее всего это КБ от rac
                return { ...p, _bytes: bytes };
            });
            const maxMem = Math.max(...normalized.map(p => p._bytes || 1));

            rphostBox.innerHTML = normalized.map(p => {
                const memGB = (p._bytes / 1024 / 1024 / 1024).toFixed(1);
                const pct = Math.min(100, Math.max(0, (p._bytes / maxMem) * 100));
                const barColor = pct > 80 ? 'var(--error)' : pct > 50 ? 'var(--warning)' : 'var(--accent)';
                return `
                    <div style="margin-bottom: 8px;">
                        <div style="display: flex; justify-content: space-between; font-size: 0.75rem; margin-bottom: 3px;">
                            <span>PID ${p.pid || '?'} (${esc(p.server)})</span>
                            <span style="color: ${barColor}">${memGB} ГБ</span>
                        </div>
                        <div style="background: rgba(255,255,255,0.05); height: 6px; border-radius: 3px; overflow: hidden;">
                            <div style="background: ${barColor}; width: ${pct}%; height: 100%; border-radius: 3px;"></div>
                        </div>
                    </div>`;
            }).join('');
        }
    }

    if (topBasesBox) {
        const bases = [...(data.databases || [])]
            .sort((a, b) => (b.sessionCount || 0) - (a.sessionCount || 0))
            .filter(b => (b.sessionCount || 0) > 0)
            .slice(0, 5);

        if (bases.length === 0) {
            topBasesBox.innerHTML = '<div class="feed-empty-state"><p>Нет активных баз</p></div>';
        } else {
            topBasesBox.innerHTML = bases.map((b, i) => `
                <div data-dbname="${esc(b.name)}" style="display: flex; justify-content: space-between; padding: 6px 0; border-bottom: 1px solid rgba(255,255,255,0.05); cursor:pointer; transition:background 0.15s;" onmouseover="this.style.background='rgba(255,255,255,0.04)'" onmouseout="this.style.background=''">
                    <div style="display: flex; align-items: center; gap: 8px;">
                        <span style="color: rgba(255,255,255,0.3); font-size: 0.8rem;">#${i + 1}</span>
                        <span style="font-weight: 500; font-size: 0.85rem">${esc(b.name)}</span>
                    </div>
                    <div style="display: flex; gap: 10px; font-size: 0.75rem; align-items: center;">
                        <span style="color: var(--accent);"><span class="material-symbols-sharp" style="font-size:1rem; vertical-align:middle">person</span> ${b.sessionCount}</span>
                        ${b.blockingSessions > 0 ? `<span style="color: var(--error);"><span class="material-symbols-sharp" style="font-size:1rem; vertical-align:middle">lock</span> ${b.blockingSessions}</span>` : ''}
                        <span class="material-symbols-sharp" style="opacity:0.25;font-size:0.9rem; vertical-align:middle">open_in_new</span>
                    </div>
                </div>
            `).join('');
        }
    }
}

function renderEventItem(p, isHistory = false) {
    return `
        <div class="feed-item ${isHistory ? 'history-item' : ''}">
            <div class="feed-item-icon ${p.type}">
                <span class="material-symbols-sharp">${p.icon}</span>
            </div>
            <div class="feed-item-content">
                <div class="feed-item-title">${esc(p.title)}</div>
                <div class="feed-item-detail">${p.detail}</div>
            </div>
            <div class="feed-item-meta">
                <span class="feed-item-time">${p.time}</span>
                <span class="feed-item-tag ${p.type}">${p.tag}</span>
            </div>
        </div>
    `;
}

// ===== Отрисовка: Серверы (Redesign / Grouping & Progress Bars) =====
function renderServers(data) {
    const c = $('serversContent');
    const serverMap = {};
    data.databases.forEach(db => {
        const h = (db.server || '').split(':')[0];
        if (!serverMap[h]) serverMap[h] = [];
        serverMap[h].push(db);
    });

    const hosts = Object.keys(serverMap).sort();
    if (hosts.length === 0) {
        c.innerHTML = '<div class="empty-state">Нет данных</div>';
        return;
    }

    // Группировка серверов по контуру (на основе метаданных баз)
    const hostGroups = { PROD: [], DEV: [] };
    hosts.forEach(h => {
        const dbs = serverMap[h];
        const env = (dbs[0] && dbs[0].environment) ? dbs[0].environment.toUpperCase() : 'PROD';
        if (!hostGroups[env]) hostGroups[env] = [];
        hostGroups[env].push(h);
    });

    let html = '';
    const groupOrder = Object.keys(hostGroups).sort((a, b) => a === 'PROD' ? -1 : 1);

    groupOrder.forEach(groupName => {
        const groupHosts = hostGroups[groupName];
        if (groupHosts.length === 0) return;

        html += `<div class="server-group-header ${groupName.toLowerCase()}">
                    <span class="material-symbols-sharp">layers</span> ${groupName} КОНТУР (${groupHosts.length})
                 </div>`;

        groupHosts.forEach(h => {
            const dbs = serverMap[h];
            const okCount = dbs.filter(d => (d.status ?? 0) === 1).length;
            const errCount = dbs.filter(d => (d.status ?? 0) === 0).length;
            const m = data.serverMetrics.find(sm => (sm.server || '').toLowerCase() === h.toLowerCase());

            let resourceHtml = '';
            let portsHtml = '';
            let ip = '—';

            if (m) {
                ip = m.server;
                const getFillClass = (val) => val > 90 ? 'err' : (val > 70 ? 'warn' : 'ok');

                // CPU & RAM
                const cpuVal = Math.round(m.cpuLoad || 0);
                const cpuFreq = m.cpuMaxClockSpeed ? (m.cpuMaxClockSpeed / 1000).toFixed(1) + 'GHz' : '—';
                const cpuInfo = m.cpuCores ? `${m.cpuCores}C/${m.cpuThreads}T @ ${cpuFreq}` : '';

                const ramUsedVal = m.totalRamMb > 0 ? Math.round(((m.totalRamMb - m.freeRamMb) / m.totalRamMb) * 100) : 0;
                const totalRamGb = Math.round(m.totalRamMb / 1024);

                resourceHtml = `
                    <div class="server-node-resources">
                        <div class="res-row">
                            <div class="res-row-meta">
                                <span><span class="material-symbols-sharp" style="margin-right:4px; opacity:0.5; font-size:1rem">developer_board</span> CPU ${cpuInfo}</span>
                                <span>${cpuVal}%</span>
                            </div>
                            <div class="res-progress-bg">
                                <div class="res-progress-fill ${getFillClass(cpuVal)}" style="width: ${cpuVal}%"></div>
                            </div>
                        </div>
                        <div class="res-row">
                            <div class="res-row-meta">
                                <span><span class="material-symbols-sharp" style="margin-right:4px; opacity:0.5">memory</span> RAM [${totalRamGb}GB TOTAL]</span>
                                <span>${ramUsedVal}% (${Math.round(m.freeRamMb / 1024)}GB Free)</span>
                            </div>
                            <div class="res-progress-bg">
                                <div class="res-progress-fill ${getFillClass(ramUsedVal)}" style="width: ${ramUsedVal}%"></div>
                            </div>
                        </div>`;

                // Диски как полоски прогресса (Progress Bars) — только проблемные
                if (m.disks && m.disks.length > 0) {
                    const criticalDisks = m.disks.filter(d => {
                        const isCrit = m.criticalAlerts && m.criticalAlerts.includes(`Disk ${d.name}_Critical`);
                        const usedPct = d.sizeGb > 0 ? Math.round(((d.sizeGb - d.freeGb) / d.sizeGb) * 100) : 0;
                        return isCrit || usedPct >= 90;
                    });

                    criticalDisks.forEach(d => {
                        const usedPct = d.sizeGb > 0 ? Math.round(((d.sizeGb - d.freeGb) / d.sizeGb) * 100) : 0;
                        const diskLabel = d.label ? `${esc(d.name)} [${esc(d.label)}]` : esc(d.name);
                        const isCrit = m.criticalAlerts && m.criticalAlerts.includes(`Disk ${d.name}_Critical`);
                        const diskStatusClass = isCrit ? 'err' : 'warn';

                        resourceHtml += `
                            <div class="res-row disk-alert-row">
                                <div class="res-row-meta">
                                    <span><span class="material-symbols-sharp" style="margin-right:4px; ${isCrit ? 'color:var(--error)' : 'color:var(--warning)'}">database</span> ${diskLabel} [${d.sizeGb}GB]</span>
                                    <span>${usedPct}% (${d.freeGb}GB free)</span>
                                </div>
                                <div class="res-progress-bg">
                                    <div class="res-progress-fill ${diskStatusClass}" style="width: ${usedPct}%"></div>
                                </div>
                            </div>`;
                    });
                }

                resourceHtml += `</div>`;
            }

            html += `
                <div class="server-node">
                    <div class="server-node-header">
                        <div class="server-node-title">
                            <h4><span class="material-symbols-sharp">dns</span> ${esc(h)}</h4>
                        </div>
                    </div>

                    ${resourceHtml}

                    <div class="server-node-stats">
                        <div class="node-stat-pill" title="Всего баз в мониторинге">BASES: ${dbs.length}</div>
                        ${okCount ? `<div class="node-stat-pill success" title="Работают исправно">OK: ${okCount}</div>` : ''}
                        ${errCount ? `<div class="node-stat-pill error" title="Обнаружены ошибки">ERR: ${errCount}</div>` : ''}
                        ${m && m.uptimeSeconds ? `<div class="node-stat-pill" title="Время работы сервера"><span class="material-symbols-sharp" style="margin-right:3px;opacity:0.5;font-size:0.9rem">schedule</span>${fmtUptime(m.uptimeSeconds)}</div>` : ''}
                    </div>
                </div>`;
        });
    });
    c.innerHTML = html;

    // [2] Индикаторы offline-серверов (последнее обновление > 120 сек)
    const nowMs = Date.now();
    document.querySelectorAll('.server-node').forEach(node => {
        const srv = node.querySelector('h4')?.textContent?.trim().replace(/^.\s+/, '');
        if (!srv) return;
        const m = allData.serverMetrics.find(sm => sm.server?.toLowerCase() === srv.toLowerCase());
        if (!m) return;
        const updAt = m.updatedAt ? new Date(m.updatedAt).getTime() : 0;
        const ageSec = updAt ? Math.round((nowMs - updAt) / 1000) : 999999;
        if (ageSec > 120) {
            node.style.opacity = '0.45';
            node.style.border = '1px solid rgba(239,68,68,0.35)';
            const hdr = node.querySelector('.server-node-header');
            if (hdr && !hdr.querySelector('.offline-badge')) {
                const badge = document.createElement('span');
                badge.className = 'offline-badge status-badge error';
                badge.innerHTML = '<span class="material-symbols-sharp" style="margin-right:4px">wifi_off</span>Нет связи';
                badge.title = `Последний ответ: ${ageSec} с назад`;
                badge.style.cssText = 'margin-left:auto; font-size:0.7rem;';
                hdr.querySelector('.server-node-title')?.after(badge);
            }
        }
    });
}

// ===== Отрисовка: Базы данных =====
function renderDatabases(data) {
    const tb = $('databasesBody');

    // Фильтрация по правам доступа к объектам (AllowedDatabases)
    const filteredDbs = data.databases.filter(db => isDatabaseAllowed(db));

    if (filteredDbs.length === 0) {
        tb.innerHTML = '<tr><td colspan="8" class="empty-state">Нет данных</td></tr>';
        return;
    }

    updateSortHeaders(tb.closest('table'));

    // Автосортировка: если не выбрана пользовательская сортировка
    const dbPriority = db => {
        let p = 0;
        const isProd = (db.environment || 'PROD').toUpperCase() === 'PROD';

        if ((db.status ?? 0) === 0) p += 10000;

        if (isProd) {
            p += 100;
            if ((db.sessionsDeny || '').toLowerCase() === 'on') p += 500;
            if ((db.scheduledJobsDeny || '').toLowerCase() === 'on') p += 250;
        } else {
            if ((db.sessionsDeny || '').toLowerCase() === 'on') p += 2;
            if ((db.scheduledJobsDeny || '').toLowerCase() === 'on') p += 1;
        }
        return p;
    };

    const groups = groupBy(filteredDbs, groupConfig.databases);
    if (groups) {
        let globalIdx = 1;
        const groupKeys = Object.keys(groups);
        if (window.sortFn && sortConfig.tab === 'databases') {
            groupKeys.sort((a, b) => window.sortFn(groups[a][0], groups[b][0]));
        } else {
            // Группы с проблемами — наверх
            groupKeys.sort((a, b) => {
                const pa = Math.max(...groups[a].map(dbPriority));
                const pb = Math.max(...groups[b].map(dbPriority));
                if (pa !== pb) return pb - pa;
                return a.localeCompare(b);
            });
        }
        tb.innerHTML = groupKeys.map(g => {
            // Внутри группы — тоже сортируем
            let sorted = [...groups[g]];
            if (window.sortFn && sortConfig.tab === 'databases') {
                sorted.sort(window.sortFn);
            } else {
                sorted.sort((a, b) => {
                    const pDiff = dbPriority(b) - dbPriority(a);
                    if (pDiff !== 0) return pDiff;
                    return (a.name || '').localeCompare(b.name || '');
                });
            }
            return `
                <tr class="group-header"> <td colspan="10"><span class="material-symbols-sharp">layers</span> ${esc(g)} (${groups[g].length})</td></tr>
                    ${sorted.map(db => renderDatabaseRow(db, globalIdx++)).join('')}
            `;
        }).join('');
    } else {
        let sorted = [...filteredDbs];
        if (window.sortFn && sortConfig.tab === 'databases') {
            sorted.sort(window.sortFn);
        } else {
            sorted.sort((a, b) => {
                const pDiff = dbPriority(b) - dbPriority(a);
                if (pDiff !== 0) return pDiff;
                return (a.name || '').localeCompare(b.name || '');
            });
        }
        tb.innerHTML = sorted.map((db, idx) => renderDatabaseRow(db, idx + 1)).join('');
    }
}

function renderDatabaseRow(db, idx) {
    const statusClass = (db.status ?? 0) === 1 ? 'ok' : 'error';
    const statusIcon = (db.status ?? 0) === 1 ? 'check_circle' : 'error';
    const envClass = (db.environment || 'PROD').toLowerCase();
    const pinId = `db:${db.server}:${db.name}`;
    const isPinned = pinnedItems.includes(pinId);

    // Логика блокировок
    let locksHtml = '';
    const sDeny = (db.sessionsDeny || '').toLowerCase();
    const jDeny = (db.scheduledJobsDeny || '').toLowerCase();

    if (sDeny === 'on') {
        locksHtml += '<span class="material-symbols-sharp" style="color:var(--warning); margin-right:5px" title="Блокировка начала сеансов">lock_person</span>';
    }
    if (jDeny === 'on') {
        locksHtml += '<span class="material-symbols-sharp" style="color:var(--warning)" title="Блокировка регламентных заданий">event_busy</span>';
    }
    if (!locksHtml) locksHtml = '<span style="opacity:0.2">—</span>';

    return `<tr>
        <td style="opacity:0.5; font-size:0.75rem; text-align:center">${idx}</td>
        <td style="font-weight:700">
            <div style="display:flex; align-items:center; gap:8px">
                <button class="pin-btn ${isPinned ? 'active' : ''}" onclick="togglePin('${pinId}')" title="Закрепить">
                    <span class="material-symbols-sharp">push_pin</span>
                </button>
                <span class="db-name" title="${esc(db.name)}">${esc(db.name)}</span>
            </div>
        </td>
        <td style="font-size:0.8rem; opacity:0.7">${esc(db.server)}</td>
        <td style="font-size:0.82rem; font-weight:600; color:var(--accent)">${esc(db.cluster || db.Cluster || '—')}</td>
        <td><span class="env-badge ${envClass}">${db.environment || 'PROD'}</span></td>
        <td style="text-align:center">${locksHtml}</td>
        <td style="text-align:center">
            <div class="access-badge ${db.isAccessible !== false ? 'ok' : 'err pulsate'}" title="${esc(db.lastAccessError || (db.isAccessible !== false ? 'СУБД доступна' : 'СУБД недоступна'))}">
                <span class="material-symbols-sharp" style="font-size:1.1rem">${db.isAccessible !== false ? 'database_check' : 'database_off'}</span>
            </div>
        </td>
        <td><span class="status-badge ${statusClass}"><span class="pulse-dot ${statusClass === 'ok' ? 'success' : 'error'}"></span>${esc(db.message || 'OK')}</span></td>
        <td>
            <span title="${esc(db._sessionAnomaly || '')}">${db.sessionCount ?? 0}</span>
            ${db._sessionAnomaly ? `
                <button class="anomaly-manage-btn" onclick="showAnomalyModal('${esc(db.name)}')" title="Управление аномальными пользователями">
                    <span class="material-symbols-sharp" style="font-size:1rem;">person_alert</span>
                </button>` : ''}
        </td>
        <td>${db.idleSessionsCount || 0}</td>
        <td><span>${db.connectionCount ?? 0}</span></td>
        <td style="white-space:nowrap; text-align:right">
            <div class="row-actions">
                <button class="action-btn ${sDeny === 'on' ? 'active' : ''}" title="Сессии: Блокировка" onclick="toggleLock('${esc(db.server)}', '${esc(db.name)}', 'sessions', ${sDeny !== 'on'})">
                    <span class="material-symbols-sharp">lock_person</span>
                </button>
                <button class="action-btn ${jDeny === 'on' ? 'active' : ''}" title="Задания: Блокировка" onclick="toggleLock('${esc(db.server)}', '${esc(db.name)}', 'jobs', ${jDeny !== 'on'})">
                    <span class="material-symbols-sharp">assignment_ind</span>
                </button>
            </div>
        </td>
    </tr>`;
}

// ===== Отрисовка: Службы 1С =====
function renderServices(data) {
    const tb = $('servicesBody');
    if (!tb) return;

    updateSortHeaders(tb.closest('table'));

    // Исключаем службы ключей — они в отдельном разделе
    let svcs = (data.services || []).filter(s => !isLicenceService(s));

    // Фильтрация по правам доступа к объектам (AllowedServices)
    svcs = svcs.filter(s => isServiceAllowed(s));

    if (svcs.length === 0) {
        tb.innerHTML = '<tr><td colspan="7" class="empty-state"><span class="material-symbols-sharp">info</span> Нет активных служб</td></tr>';
        return;
    }

    let sorted = [...svcs];
    if (window.sortFn && sortConfig.tab === 'services') {
        sorted.sort(window.sortFn);
    } else {
        // Автосорт: остановленные — наверх, потом по серверу
        sorted.sort((a, b) => {
            const sa = (a.status ?? 0) === 1 ? 0 : 1;
            const sb = (b.status ?? 0) === 1 ? 0 : 1;
            if (sa !== sb) return sb - sa; // упавшие наверх
            return (a.server || '').localeCompare(b.server || '');
        });
    }

    // Группируем по серверу — для визуального разделения
    const groups = {};
    sorted.forEach(s => {
        const host = s.server || 'Unknown';
        if (!groups[host]) groups[host] = [];
        groups[host].push(s);
    });

    let globalIdx = 1;
    // Группы с упавшими службами — наверх
    const groupKeys = Object.keys(groups).sort((a, b) => {
        const hasErrA = groups[a].some(s => (s.status ?? 0) !== 1) ? 1 : 0;
        const hasErrB = groups[b].some(s => (s.status ?? 0) !== 1) ? 1 : 0;
        if (hasErrA !== hasErrB) return hasErrB - hasErrA;
        return a.localeCompare(b);
    });

    tb.innerHTML = groupKeys.map(host => {
        const hasError = groups[host].some(s => (s.status ?? 0) !== 1);
        const rows = groups[host].map(svc => {
            const idx = globalIdx++;
            const isRun = (svc.status ?? 0) === 1;
            const pinId = `svc:${svc.server}:${svc.serviceName}`;
            const isPinned = pinnedItems.includes(pinId);

            const statusBadge = isRun
                ? `<span class="status-badge ok"><span class="pulse-dot success" style="width:7px;height:7px;margin-right:6px;"></span>Работает</span>`
                : `<span class="status-badge error"><span class="pulse-dot error" style="width:7px;height:7px;margin-right:6px;"></span>Остановлена</span>`;

            const restartedBadge = svc.restarted
                ? `<span class="status-badge warn" style="font-size:0.6rem;padding:1px 4px;cursor:pointer;"
                    onclick="toggleRestartHistory(event,'${esc(svc.server)}:${esc(svc.serviceName)}')">
                    <span class="material-symbols-sharp" style="font-size:1rem; vertical-align:middle">history</span> RESTARTED</span>`
                : '';

            return `<tr ${!isRun ? 'style="background:rgba(239,68,68,0.06)"' : ''}>
                <td style="opacity:0.5;font-size:0.75rem;text-align:center">${idx}</td>
                <td style="font-size:0.8rem;opacity:0.7">
                    <button class="pin-btn ${isPinned ? 'active' : ''}" onclick="togglePin('${pinId}')" title="Закрепить" style="margin-right:5px"><span class="material-symbols-sharp">push_pin</span></button>
                    ${esc(svc.server)}
                </td>
                <td><code style="word-break:break-all">${esc(svc.serviceName)}</code></td>
                <td>
                    <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap">
                        ${esc(svc.displayName || '—')}
                        ${restartedBadge}
                    </div>
                </td>
                <td>${statusBadge}</td>
                <td style="font-family:monospace;font-size:0.8rem;opacity:0.7">${svc.pid || '—'}</td>
                <td>
                    <div class="row-actions">
                        <button class="action-btn" title="Запустить" onclick="controlService('${esc(svc.server)}','${esc(svc.serviceName)}','start')" ${isRun ? 'disabled' : ''}><span class="material-symbols-sharp">play_arrow</span></button>
                        <button class="action-btn" title="Остановить" onclick="controlService('${esc(svc.server)}','${esc(svc.serviceName)}','stop')" ${!isRun ? 'disabled' : ''}><span class="material-symbols-sharp">stop</span></button>
                        <button class="action-btn" title="Перезапустить" onclick="controlService('${esc(svc.server)}','${esc(svc.serviceName)}','restart')"><span class="material-symbols-sharp">sync</span></button>
                        <button class="action-btn" title="Перезапуск + очистка кэша" style="color:var(--warning)" onclick="restartServiceClean('${esc(svc.server)}','${esc(svc.serviceName)}','${esc(svc.displayName || svc.serviceName)}')"><span class="material-symbols-sharp">cleaning_services</span></button>
                    </div>
                </td>
            </tr>`;
        }).join('');

        return `<tr class="group-header" ${hasError ? 'style="border-left:3px solid var(--error)"' : ''}><td colspan="7"><span class="material-symbols-sharp">dns</span> ${esc(host)} <span style="opacity:0.5;font-size:0.75rem;font-weight:400">(Служб: ${groups[host].length}${hasError ? ' ⚠' : ''})</span></td></tr>
        ${rows}`;
    }).join('');
}

// ===== Отрисовка: Процессы =====
function renderProcesses(data) {
    const tb = $('processesBody');
    if (data.processes.length === 0) {
        tb.innerHTML = '<tr><td colspan="8" class="empty-state">Нет данных</td></tr>';
        return;
    }

    updateSortHeaders(tb.closest('table'));

    // Автоотключение группировки, если юзер явно сортирует таблицу по метрикам (не по кластеру)
    let currentGrouping = groupConfig.processes;
    if (sortConfig.tab === 'processes' && sortConfig.key && sortConfig.key !== 'clusterName') {
        currentGrouping = null;
    }

    const groups = currentGrouping ? groupBy(data.processes, currentGrouping) : null;
    if (groups) {
        let globalIdx = 1;
        const groupKeys = Object.keys(groups);
        if (window.sortFn && sortConfig.tab === 'processes') {
            groupKeys.sort((a, b) => window.sortFn(groups[a][0], groups[b][0]));
        } else {
            groupKeys.sort();
        }
        tb.innerHTML = groupKeys.map(cluster => `
                <tr class="group-header">
                    <td colspan="10"><span class="material-symbols-sharp">dns</span> ${esc(cluster)} <span style="opacity:0.5; font-size:0.75rem; font-weight:400">(Процессов: ${groups[cluster].length})</span></td>
                </tr>
                ${groups[cluster].map(p => renderProcessRow(p, globalIdx++)).join('')}
            `).join('');
    } else {
        tb.innerHTML = data.processes.map((p, idx) => renderProcessRow(p, idx + 1)).join('');
    }
}

function renderProcessRow(p, idx) {
    const memValue = fmtBytes(p._bytes || 0);
    const isRun = (p.running || 'yes') === 'yes';
    const isEnable = p.isEnable !== false;
    const statusClass = isRun ? 'ok' : 'error';
    const modeClass = isEnable ? 'ok' : 'warn';

    return `<tr>
        <td style="opacity:0.5; font-size:0.75rem; text-align:center">${idx}</td>
        <td>${esc(p.clusterName || '—')}</td>
        <td style="font-size:0.8rem">${esc(p.host)}</td>
        <td style="font-family:monospace">${esc(p.pid || '')}</td>
        <td style="text-align: right;">${p.connections ?? 0}</td>
        <td style="font-family: 'JetBrains Mono', monospace; font-weight: 500; text-align: right; padding-right: 1.5rem;">${memValue}</td>
        <td style="font-size:0.75rem">${fmtTime(p.startedAt)}</td>
        <td><span class="status-badge ${modeClass}">${isEnable ? 'Включен' : 'Выключен'}</span></td>
        <td><span class="status-badge ${statusClass}"><span class="pulse-dot ${statusClass === 'ok' ? 'success' : 'error'}"></span>${isRun ? 'Работает' : 'Сбой'}</span></td>
        <td style="text-align: center;">
            <div class="row-actions">
                <button class="kick-btn" onclick="killProcess('${esc(p.host)}', ${p.pid})" title="Завершить процесс" style="color: var(--error)">
                    <span class="material-symbols-sharp">delete</span>
                </button>
            </div>
        </td>
    </tr>`;
}

// ===== Отрисовка: Сессии =====
function renderSessions(data) {
    const tb = $('sessionsBody');
    if (data.sessions.length === 0) {
        tb.innerHTML = `<tr><td colspan="8" class="empty-state"><span class="material-symbols-sharp">info</span> Нет активных сессий${sessionActiveDb !== 'ALL' ? ' для этой базы' : ''}</td></tr>`;
        return;
    }

    updateSortHeaders(tb.closest('table'));

    // Подсчитываем количество сессий для каждого пользователя по базе (для аномалий)
    const userSessionCounts = {};
    data.sessions.forEach(s => {
        const key = `${s.userName}|${s.infoBaseName}`;
        userSessionCounts[key] = (userSessionCounts[key] || 0) + 1;
    });
    // Добавляем счётчик на сессию
    data.sessions.forEach(s => {
        s._sessionCount = userSessionCounts[`${s.userName}|${s.infoBaseName}`] || 1;
    });

    const groups = groupBy(data.sessions, groupConfig.sessions);
    if (groups) {
        let globalIdx = 1;
        const groupKeys = Object.keys(groups);
        if (window.sortFn && sortConfig.tab === 'sessions') {
            groupKeys.sort((a, b) => window.sortFn(groups[a][0], groups[b][0]));
        } else {
            groupKeys.sort((a, b) => groups[b].length - groups[a].length);
        }
        tb.innerHTML = groupKeys.map(g => `
                <tr class="group-header"> <td colspan="9"><span class="material-symbols-sharp">layers</span> ${esc(g)} <span style="font-weight:400; opacity:0.7">(${groups[g].length} сес.)</span></td></tr>
                    ${groups[g].map(s => renderSessionRow(s, globalIdx++, data.databases)).join('')}
            `).join('');
    } else {
        tb.innerHTML = data.sessions.map((s, idx) => renderSessionRow(s, idx + 1, data.databases)).join('');
    }
}



function renderSessionRow(s, idx, databases = []) {
    const memValue = fmtBytes(s.memoryCurrent || s.dbMsBytesAll || 0);

    // Поиск имени базы по GUID
    let displayName = s.infoBaseName;
    if (s.infoBaseName && s.infoBaseName.includes('-')) {
        const dbInfo = databases.find(d => (d.infoBaseId || d.id || '').toLowerCase() === s.infoBaseName.toLowerCase());
        if (dbInfo) displayName = dbInfo.name;
    }

    // Логика статуса
    let isIdle = false;
    if (s.lastActiveAt) {
        const last = new Date(s.lastActiveAt);
        const diffHrs = (new Date() - last) / (1000 * 60 * 60);
        if (diffHrs > 2) isIdle = true;
    }
    const statusText = isIdle ? 'Спит' : 'Активен';
    const statusClass = isIdle ? 'warn' : 'ok';
    const statusIcon = isIdle ? '<span class="material-symbols-sharp" style="font-size:1.1rem; vertical-align:middle; margin-right:4px">bedtime</span>' : '';

    // Аномалии
    const anomalies = [];
    // Долгие транзакции (> 30 минут)
    if (s.dbMsDurationCurrent && s.dbMsDurationCurrent > 1800000) {
        anomalies.push(`Транзакция ${Math.round(s.dbMsDurationCurrent / 60000)} мин`);
    }

    // Аномалии сессий (от одного пользователя)
    const anomalyThreshold = 5;
    if (s._sessionCount && s._sessionCount > anomalyThreshold) {
        anomalies.push(`${s._sessionCount} сессий`);
    }

    const isAnomaly = anomalies.length > 0;
    const anomalyBadges = anomalies.map(a => `<span class="session-anomaly-badge" title="Аномалия">${a}</span>`).join('');
    const rowClass = isAnomaly ? 'session-anomaly' : '';

    return `<tr class="${rowClass}">
        <td style="opacity:0.5; font-size:0.75rem; text-align:center">${idx}</td>
        <td style="font-weight:600">${esc(displayName)}</td>
        <td style="font-size:0.8rem; opacity:0.7">${esc(s.server)}</td>
        <td style="font-size:0.82rem; font-weight:600; color:var(--accent)">${esc(s.cluster || '—')}</td>
        <td><span class="material-symbols-sharp" style="opacity:0.3; margin-right:5px; font-size:1.1rem">person</span>${esc(s.userName)}${anomalyBadges}</td>
        <td><span class="app-badge" title="${esc(s.appId)}">${fmtApp(s.appId)}</span></td>
        <td style="font-size:0.8rem; opacity:0.7">${esc(s.host)}</td>
        <td><span class="status-badge ${statusClass}"><span class="pulse-dot ${statusClass === 'ok' ? 'success' : 'error'}"></span>${statusIcon}${statusText}</span></td>
        <td style="font-family: 'JetBrains Mono', monospace; font-weight: 500; text-align: right; padding-right: 1.5rem;">${memValue}</td>
        <td style="text-align: center;">
            <div class="row-actions">
                <button class="kick-btn" onclick="kickSession('${esc(s.server)}','${esc(s.infoBaseId)}','${esc(s.sessionId)}')" title="Завершить сеанс">
                    <span class="material-symbols-sharp">logout</span>
                </button>
            </div>
        </td>
    </tr> `;
}

function updateSessionDbFilter(databases) {
    const filter = $('sessionDbFilter');
    if (!filter) return;

    const currentVal = filter.value;
    const dbNames = [...new Set(databases.map(db => db.name))].sort();

    let html = '<option value="ALL">Все базы данных</option>';
    dbNames.forEach(name => {
        html += `<option value="${esc(name)}" ${name === currentVal ? 'selected' : ''}> ${esc(name)}</option>`;
    });

    if (filter.innerHTML !== html) {
        filter.innerHTML = html;
    }
}

// ===== Лицензии =====
function renderLicenses(data) {
    const lc = $('licensesContent');
    const tb = $('licenseDetailBody');
    if (data.licenses.length === 0) {
        lc.innerHTML = '<div class="empty-state">Ожидание...</div>';
        return;
    }
    const total = data.licenses.reduce((s, l) => s + (l.count || 0), 0);
    lc.innerHTML = `<div class="license-summary" >
                <div class="compact-list-item ${activeLicenseApp === null ? 'active' : ''}" style="font-weight:800;border-bottom:2px solid var(--border); cursor:pointer" onclick="setLicenseFilter(null)">
                    <div class="item-left"><div class="item-name">Всего</div></div><span class="item-status" style="background:var(--accent-glow);color:var(--accent);font-size:0.85rem">${total}</span>
                </div>
        ${data.licenses.map(l => `<div class="compact-list-item ${activeLicenseApp === l.appId ? 'active' : ''}" style="cursor:pointer" onclick="setLicenseFilter('${l.appId}')">
            <div class="item-left"><div class="item-name">${esc(fmtApp(l.appId))}</div><div class="item-detail">${esc(l.appId)}</div></div>
            <span class="item-status" style="background:var(--accent-glow);color:var(--accent)">${l.count}</span>
        </div>`).join('')
        }
    </div> `;

    let sessWithApp = data.sessions.filter(s => s.appId && s.appId !== 'BackgroundJob');
    if (activeLicenseApp) sessWithApp = sessWithApp.filter(s => s.appId === activeLicenseApp);

    // Применяем текущую сортировку (по правилам для сессий)
    if (sortConfig.key && sortConfig.tab === 'licenses') {
        const key = sortConfig.key;
        const dir = sortConfig.direction === 'asc' ? 1 : -1;

        // Маппинг ключей: память и статус сессий для лицензий
        const keyMap = { status: '_statusSort', memoryCurrent: '_memSort' };
        const resolvedKey = keyMap[key] || key;

        // Обогащение
        const now = new Date();
        sessWithApp.forEach(s => {
            const diffHrs = s.lastActiveAt ? (now - new Date(s.lastActiveAt)) / 3600000 : 0;
            s._statusSort = diffHrs > 2 ? 1 : 0;
            s._memSort = s.memoryCurrent || s.dbMsBytesAll || 0;
        });

        sessWithApp.sort((a, b) => {
            let valA = a[resolvedKey], valB = b[resolvedKey];
            if (valA === null || valA === undefined) return 1;
            if (valB === null || valB === undefined) return -1;
            if (typeof valA === 'number' && typeof valB === 'number') return (valA - valB) * dir;
            const sA = String(valA).toLowerCase(), sB = String(valB).toLowerCase();
            if (sA < sB) return -dir;
            if (sA > sB) return dir;
            return 0;
        });
    }

    updateSortHeaders(tb ? tb.closest('table') : null);

    tb.innerHTML = sessWithApp.length === 0 ? '<tr><td colspan="6" class="loading" style="padding:3rem 0; opacity:0.5"><div style="display:flex; flex-direction:column; align-items:center; gap:10px"><span class="material-symbols-sharp" style="font-size:2rem">info</span><div>Данные сессий для выбранного фильтра отсутствуют</div></div></td></tr>' : sessWithApp.map((s, idx) => `<tr><td style="opacity:0.5; font-size:0.75rem; text-align:center">${idx + 1}</td><td style="font-weight:600">${esc(s.infoBaseName)}</td><td>${esc(s.userName) || '—'}</td><td><span class="app-badge">${esc(fmtApp(s.appId))}</span></td><td>${esc(s.host) || '—'}</td><td style="text-align: right;">${fmtTime(s.startedAt)}</td></tr> `).join('');
}

window.setLicenseFilter = (appId) => { activeLicenseApp = appId; renderAll(); };

// ===== Отрисовка: Логи =====
let logsInterval;
async function fetchLogs() {
    try {
        const r = await fetch('/api/admin/logs');
        if (r.ok) {
            const data = await r.json();
            allData.logs = data; // Сохраняем для экспорта
            renderLogs(data);
        }
    } catch (e) { console.log('Ошибка получения логов:', e); }
}

function renderLogs(logs) {
    const consoleEl = $('logsConsole');
    if (!logs || logs.length === 0) {
        consoleEl.innerHTML = '<div class="empty-state">Логи пусты</div>';
        return;
    }

    // Проверяем, находится ли пользователь внизу консоли
    const isAtBottom = consoleEl.scrollHeight - consoleEl.scrollTop <= consoleEl.clientHeight + 50;

    // Собираем HTML для новых элементов
    const fragment = document.createDocumentFragment();
    const template = document.createElement('template');

    logs.forEach(log => {
        const time = new Date(log.timestamp).toLocaleTimeString('ru-RU');
        const html = `<div class="log-item ${log.level.toLowerCase()}"><span class="log-time">${time}</span><span class="log-level">${esc(log.level)}</span><span class="log-msg">${esc(log.message)}</span>${log.exception ? `<span class="log-exc">${esc(log.exception)}</span>` : ''}</div>`;
        template.innerHTML = html.trim();
        fragment.appendChild(template.content.firstChild);
    });

    // Очищаем и добавляем за один раз (меньше перерисовок, чем innerHTML)
    consoleEl.textContent = '';
    consoleEl.appendChild(fragment);

    // Если был внизу, прокручиваем к новым записям
    if (isAtBottom) {
        consoleEl.scrollTop = consoleEl.scrollHeight;
    }
}

$('clearLogsBtn').addEventListener('click', async () => {
    if (confirm('Очистить все логи?')) {
        const r = await fetch('/api/admin/logs/clear', {
            method: 'POST',
            headers: { 'X-CSRF-TOKEN': getCookie('XSRF-TOKEN') }
        });
        if (r.ok) $('logsConsole').innerHTML = '<div class="empty-state">Логи очищены</div>';
    }
});

// ===== Службы RAS =====
function renderRasServices(data) {
    const list = (data.rasServices || []).filter(s => isEnvAllowed(s.environment));
    const container = $('rasBody');
    if (!container) return;

    if (list.length === 0) {
        container.innerHTML = `<tr><td colspan="6" class="empty-state">Службы RAS не найдены</td></tr>`;
        return;
    }

    container.innerHTML = list.map((s, i) => {
        const isRun = s.status === 1;
        const statusClass = isRun ? 'ok' : 'error';
        let stateRus = (s.state || '').toLowerCase() === 'running' ? 'Работает' : 
                          (s.state || '').toLowerCase() === 'stopped' ? 'Остановлена' : 
                          (s.state || '').toLowerCase() === 'unknown' ? 'Неизвестно' : s.state;
        
        // Переопределение текста, если системно работает, но логически — ошибка
        if (!isRun && (s.state || '').toLowerCase() === 'running') {
            stateRus = 'НЕДОСТУПЕН';
        }

        const msg = s.message || (isRun ? 'OK' : 'RAC Error / Timeout');

        return `
        <tr>
            <td style="opacity:0.5;text-align:center">${i + 1}</td>
            <td>${esc(s.server)}</td>
            <td style="font-family:monospace">${s.port}</td>
            <td style="font-weight:600;color:var(--accent)">${esc(s.clusterName)}</td>
            <td><span class="status-badge ${statusClass}" title="${esc(msg)}"><span class="pulse-dot ${isRun ? 'success' : 'error'}"></span>${esc(stateRus)}</span></td>
            <td style="text-align:right">
                <div class="row-actions">
                    <button class="action-btn" title="Запустить" onclick="manageService('${esc(s.server)}','ras','start')" ${isRun ? 'disabled' : ''}><span class="material-symbols-sharp">play_arrow</span></button>
                    <button class="action-btn" title="Остановить" onclick="manageService('${esc(s.server)}','ras','stop')" ${!isRun ? 'disabled' : ''}><span class="material-symbols-sharp">stop</span></button>
                    <button class="action-btn" title="Перезапустить" onclick="manageService('${esc(s.server)}','ras','restart')"><span class="material-symbols-sharp">restart_alt</span></button>
                </div>
            </td>
        </tr>`;
    }).join('');
    initResizableColumns();
}

// ===== [9] OneSMonitor Service Monitoring =====
// ===== [9] OneSMonitor Service Monitoring =====
function renderMonitor(data) {
    const inner = $('monitorAppInner');
    const badge = $('monitorStatusBadge');
    if (!inner) return;
    
    const s = data.appService;
    if (!s) {
        inner.innerHTML = `<div class="empty-state">Ожидание данных от мониторинга OneS Monitor...</div>`;
        if (badge) badge.innerHTML = '';
        return;
    }
    
    const isRun = s.status === 1;
    const statusClass = isRun ? 'ok' : 'error';
    const stateRus = (s.state || '').toLowerCase() === 'running' ? 'Работает' : 
                     (s.state || '').toLowerCase() === 'stopped' ? 'Остановлена' : 
                     (s.state || '').toLowerCase() === 'unknown' ? 'Неизвестно' : s.state;

    if (badge) {
        badge.innerHTML = `
            <span class="status-badge ${statusClass}" style="font-size:0.75rem; padding:4px 12px; border-radius:100px; display:inline-flex; align-items:center; gap:8px">
                <span class="pulse-dot ${isRun ? 'success' : 'error'}" style="width:8px; height:8px"></span>
                ${stateRus}
            </span>`;
    }
                     
    inner.innerHTML = `
        <div class="service-monitor-node">
            <div style="display:grid; grid-template-columns: repeat(auto-fit, minmax(280px, 1fr)); gap: 1.5rem; margin-bottom: 1.5rem;">
                <div class="metric-card glass-effect" style="padding: 1.5rem; border: 1px solid var(--border); border-radius: 16px; background: var(--card-bg);">
                    <div style="font-size:0.7rem; color:var(--text-muted); text-transform:uppercase; margin-bottom:8px; font-weight:800; letter-spacing:0.5px">Имя службы</div>
                    <div style="font-family:'JetBrains Mono'; font-weight:700; font-size:1.1rem; color:var(--accent)">${esc(s.serviceName)}</div>
                </div>
                <div class="metric-card glass-effect" style="padding: 1.5rem; border: 1px solid var(--border); border-radius: 16px; background: var(--card-bg);">
                    <div style="font-size:0.7rem; color:var(--text-muted); text-transform:uppercase; margin-bottom:8px; font-weight:800; letter-spacing:0.5px">Хост системы</div>
                    <div style="font-weight:700; font-size:1.1rem">${esc(s.server)}</div>
                </div>
                <div class="metric-card glass-effect" style="padding: 1.5rem; border: 1px solid var(--border); border-radius: 16px; background: var(--card-bg);">
                    <div style="font-size:0.7rem; color:var(--text-muted); text-transform:uppercase; margin-bottom:8px; font-weight:800; letter-spacing:0.5px">PID Процесса</div>
                    <div style="font-family:'JetBrains Mono'; font-weight:700; font-size:1.1rem">${s.pid || '—'}</div>
                </div>
            </div>
            
            <div class="metric-card glass-effect" style="padding: 1.5rem; margin-bottom: 1.5rem; border: 1px solid var(--border); border-radius: 16px; background: var(--card-bg);">
                <div style="font-size:0.7rem; color:var(--text-muted); text-transform:uppercase; margin-bottom:8px; font-weight:800; letter-spacing:0.5px">Расположение исполняемого файла</div>
                <div style="font-family:'JetBrains Mono'; font-size:0.85rem; word-break:break-all; opacity:0.8">${esc(s.pathName || '—')}</div>
            </div>
            
            <div style="background: rgba(var(--accent-rgb), 0.05); border-radius: 20px; padding: 1.5rem; border: 1px solid var(--border);">
                <div style="font-size:0.8rem; font-weight:800; color:var(--text-muted); margin-bottom:1.5rem; display:flex; align-items:center; gap:8px; text-transform:uppercase; letter-spacing:1px">
                    <span class="material-symbols-sharp" style="font-size:1.2rem; color:var(--accent)">terminal</span>
                    Консоль управления
                </div>
                <div class="row-actions" style="opacity:1; transform:none; position:static; display:flex; gap:1rem; flex-wrap:wrap">
                    <button class="action-btn active" style="padding:12px 24px; font-size:0.85rem; font-weight:700; flex:1; min-width:180px; justify-content:center; border-radius:12px" title="Запустить" onclick="manageService('','monitor','start')" ${isRun ? 'disabled' : ''}>
                        <span class="material-symbols-sharp">play_arrow</span> ЗАПУСТИТЬ
                    </button>
                    <button class="action-btn" style="padding:12px 24px; font-size:0.85rem; font-weight:700; flex:1; min-width:180px; justify-content:center; border-radius:12px; color:var(--error)" title="Остановить" onclick="manageService('','monitor','stop')" ${!isRun ? 'disabled' : ''}>
                        <span class="material-symbols-sharp">stop</span> ОСТАНОВИТЬ
                    </button>
                    <button class="action-btn" style="padding:12px 24px; font-size:0.85rem; font-weight:700; flex:1; min-width:180px; justify-content:center; border-radius:12px" title="Перезапустить" onclick="manageService('','monitor','restart')">
                        <span class="material-symbols-sharp">restart_alt</span> ПЕРЕЗАПУСТИТЬ
                    </button>
                </div>
            </div>
        </div>`;
}

// ===== Навигация =====


// ===== Группировка данных =====
function updateTableActions() {
    const container = $('tableActions');
    if (!container) return;
    if (activeTab === 'sessions') {
        container.innerHTML = `<div class="group-controls"><span>Группировка:</span><button class="filter-btn ${groupConfig.sessions === null ? 'active' : ''}" onclick="setGroup('sessions', null)">Нет</button><button class="filter-btn ${groupConfig.sessions === 'infoBaseName' ? 'active' : ''}" onclick="setGroup('sessions', 'infoBaseName')">По базе</button><button class="filter-btn ${groupConfig.sessions === 'userName' ? 'active' : ''}" onclick="setGroup('sessions', 'userName')">По пользователю</button></div>`;
    } else if (activeTab === 'databases') {
        container.innerHTML = `<div class="group-controls" ><span>Группировка:</span><button class="filter-btn ${groupConfig.databases === null ? 'active' : ''}" onclick="setGroup('databases', null)">Нет</button><button class="filter-btn ${groupConfig.databases === 'server' ? 'active' : ''}" onclick="setGroup('databases', 'server')">По серверу</button></div> `;
    } else if (activeTab === 'processes') {
        container.innerHTML = `<div class="group-controls"><span>Группировка:</span><button class="filter-btn ${groupConfig.processes === null ? 'active' : ''}" onclick="setGroup('processes', null)">Нет</button><button class="filter-btn ${groupConfig.processes === 'clusterName' ? 'active' : ''}" onclick="setGroup('processes', 'clusterName')">По кластеру</button></div>`;
    } else container.innerHTML = '';
    initResizableColumns();
}

window.setGroup = (tab, key) => { groupConfig[tab] = key; renderAll(); };

// Вспомогательная функция для сравнения значений при сортировке
function compareValues(a, b, direction) {
    if (a === b) return 0;
    if (a === null || a === undefined || a === '') return 1; // Пустые значения в конец
    if (b === null || b === undefined || b === '') return -1;

    const valA = (typeof a === 'string') ? a.toLowerCase() : a;
    const valB = (typeof b === 'string') ? b.toLowerCase() : b;

    if (valA < valB) return direction === 'asc' ? -1 : 1;
    if (valA > valB) return direction === 'asc' ? 1 : -1;
    return 0;
}


// Сортировка: глобальная делегация кликов (надежно работает с динамическим DOM).
document.addEventListener('click', handleHeaderClick);

document.querySelectorAll('.env-btn').forEach(btn => btn.addEventListener('click', () => { document.querySelectorAll('.env-btn').forEach(b => b.classList.remove('active')); btn.classList.add('active'); activeEnv = btn.dataset.env; renderAll(); }));
// Обработка статус-фильтров (Pills)
document.querySelectorAll('.filter-pill').forEach(btn => {
    btn.addEventListener('click', () => {
        document.querySelectorAll('.filter-pill').forEach(b => b.classList.remove('active'));
        btn.classList.add('active');
        activeStatus = btn.dataset.status;
        renderAll();
    });
});

// Обработка фильтра баз данных для сессий
const sessionDbFilter = $('sessionDbFilter');
if (sessionDbFilter) {
    sessionDbFilter.addEventListener('change', e => {
        sessionActiveDb = e.target.value;
        renderAll();
    });
}

let searchTimeout;
searchInput.addEventListener('input', () => { clearTimeout(searchTimeout); searchTimeout = setTimeout(() => { searchQuery = searchInput.value.trim(); renderAll(); }, 250); });

$('sidebarToggle').addEventListener('click', () => sidebar.classList.toggle('open'));

// Логика применения интервала Zabbix удалена (перенесена в SettingsController)

$('logoutBtn').addEventListener('click', async () => {
    if (confirm('Вы уверены, что хотите выйти?')) {
        await fetch('/api/auth/logout', {
            method: 'POST',
            headers: { 'X-CSRF-TOKEN': getCookie('XSRF-TOKEN') }
        });
        window.location.href = '/login.html';
    }
});

// ===== Тема оформления =====
const themeToggle = $('themeToggle');
const savedTheme = localStorage.getItem('theme') || 'dark';
document.documentElement.setAttribute('data-theme', savedTheme);
function updateThemeIcon(t) {
    const icon = document.getElementById('themeIcon');
    if (icon) {
        icon.textContent = t === 'dark' ? 'light_mode' : 'dark_mode';
    }
}
updateThemeIcon(savedTheme);
themeToggle.addEventListener('click', () => {
    const cur = document.documentElement.getAttribute('data-theme');
    const next = cur === 'dark' ? 'light' : 'dark';
    document.documentElement.setAttribute('data-theme', next);
    localStorage.setItem('theme', next);
    updateThemeIcon(next);
});

// ===== Скроллинг (Scroll Buttons) =====
function cinematicScrollTo(targetY, duration = 800) {
    const startY = window.pageYOffset || document.documentElement.scrollTop;
    const distance = targetY - startY;
    let startTime = null;

    function animation(currentTime) {
        if (startTime === null) startTime = currentTime;
        const timeElapsed = currentTime - startTime;
        const progress = Math.min(timeElapsed / duration, 1);

        // Функция плавности easeInOutCubic (плавный разгон и замедление)
        const ease = progress < 0.5
            ? 4 * progress * progress * progress
            : 1 - Math.pow(-2 * progress + 2, 3) / 2;

        window.scrollTo(0, startY + distance * ease);
        if (timeElapsed < duration) requestAnimationFrame(animation);
    }
    requestAnimationFrame(animation);
}

const scrollTopBtn = $('scrollTopBtn');
const scrollBottomBtn = $('scrollBottomBtn');

if (scrollTopBtn) {
    scrollTopBtn.addEventListener('click', (e) => {
        e.preventDefault();
        cinematicScrollTo(0, 800);
    });
}

if (scrollBottomBtn) {
    scrollBottomBtn.addEventListener('click', (e) => {
        e.preventDefault();
        cinematicScrollTo(document.documentElement.scrollHeight, 800);
    });
}

// Показать/скрыть кнопки при скролле
window.addEventListener('scroll', () => {
    const st = window.pageYOffset || document.documentElement.scrollTop;
    const sh = document.documentElement.scrollHeight;
    const ch = document.documentElement.clientHeight;

    // Показываем кнопку "Вверх" если отскроллили вниз на 300px
    if (st > 300) {
        scrollTopBtn?.classList.add('visible');
    } else {
        scrollTopBtn?.classList.remove('visible');
    }

    // Показываем кнопку "Вниз" если до конца скролла еще далеко
    if (sh - st - ch > 300) {
        scrollBottomBtn?.classList.add('visible');
    } else {
        scrollBottomBtn?.classList.remove('visible');
    }
});

// ===== Изменение размера сайдбара =====
const resizer = $('sidebarResizer');
let isResizing = false;
resizer.addEventListener('mousedown', () => { isResizing = true; resizer.classList.add('active'); document.body.classList.add('resizing'); document.body.style.cursor = 'col-resize'; });
document.addEventListener('mousemove', (e) => { if (!isResizing) return; let w = e.clientX; if (w < 180) w = 180; if (w > 600) w = 600; document.documentElement.style.setProperty('--sidebar-width', w + 'px'); });
document.addEventListener('mouseup', () => { if (!isResizing) return; isResizing = false; resizer.classList.remove('active'); document.body.classList.remove('resizing'); document.body.style.cursor = 'default'; });

// ===== Командная панель (Command Palette) =====
function togglePalette(show) {
    const p = $('commandPalette');
    if (!p) return;
    paletteData.visible = show;
    p.style.display = show ? 'flex' : 'none';
    if (show) {
        $('paletteInput').value = '';
        $('paletteInput').focus();
        showPaletteResults('');
    }
}

// Вспомогательная функция: форматировать аптайм в читаемый вид
function fmtUptime(seconds) {
    if (!seconds || seconds <= 0) return '—';
    const d = Math.floor(seconds / 86400);
    const h = Math.floor((seconds % 86400) / 3600);
    const m = Math.floor((seconds % 3600) / 60);
    if (d > 0) return `${d}д ${h}ч`;
    if (h > 0) return `${h}ч ${m}м`;
    return `${m}м`;
}

function showPaletteResults(query) {
    const q = query.toLowerCase();
    const results = [];

    // Базы
    allData.databases.forEach(db => {
        if (!q || db.name.toLowerCase().includes(q) || (db.server && db.server.toLowerCase().includes(q))) {
            results.push({
                type: 'DATABASE', icon: 'database',
                title: db.name, detail: `${db.server} · ${db.environment || 'PROD'}`,
                id: `db:${db.server}:${db.name}`, tab: 'databases'
            });
        }
    });

    // Службы
    allData.services.forEach(s => {
        if (!q || s.displayName.toLowerCase().includes(q) || s.server.toLowerCase().includes(q)) {
            results.push({
                type: 'SERVICE', icon: 'monitor_heart',
                title: s.displayName, detail: `${s.server} · ${s.state || '—'}`,
                id: `svc:${s.server}:${s.serviceName}`, tab: 'services'
            });
        }
    });

    // Серверы
    const seenServers = new Set();
    allData.serverMetrics.forEach(m => {
        if (!m.server) return;
        if (seenServers.has(m.server)) return;
        seenServers.add(m.server);
        if (!q || m.server.toLowerCase().includes(q)) {
            const cpu = m.cpuLoad ? `CPU ${Math.round(m.cpuLoad)}%` : '';
            const ram = m.totalRamMb ? `RAM ${Math.round(((m.totalRamMb - m.freeRamMb) / m.totalRamMb) * 100)}%` : '';
            results.push({
                type: 'SERVER', icon: 'dns',
                title: m.server.split(':')[0], detail: [cpu, ram].filter(Boolean).join(' · ') || 'Сервер',
                id: `srv:${m.server}`, tab: 'servers'
            });
        }
    });

    // Пользователи сессий
    if (q.length >= 2) {
        const seenUsers = new Set();
        allData.sessions.forEach(s => {
            if (!s.userName || seenUsers.has(s.userName)) return;
            if (!s.userName.toLowerCase().includes(q)) return;
            seenUsers.add(s.userName);
            results.push({
                type: 'USER', icon: 'person',
                title: s.userName, detail: `${s.server || ''} · ${s.infoBaseName || ''}`,
                id: `ses:${s.server}:${s.userName}`, tab: 'sessions'
            });
        });
    }

    paletteData.results = results.slice(0, 12);
    paletteData.selectedIndex = 0;
    renderPaletteResults();
}

function renderPaletteResults() {
    const container = $('paletteResults');
    if (!container) return;

    if (paletteData.results.length === 0) {
        container.innerHTML = '<div class="empty-state">Ничего не найдено</div>';
        return;
    }

    container.innerHTML = paletteData.results.map((r, i) => `
        <div class="palette-item ${i === paletteData.selectedIndex ? 'selected' : ''}" onclick="paletteSelect(${i})">
            <span class="material-symbols-sharp" style="width:24px; opacity:0.6">${r.icon || 'search'}</span>
            <div style="flex:1; min-width:0">
                <div style="font-weight:700; overflow:hidden; text-overflow:ellipsis; white-space:nowrap">${esc(r.title)}</div>
                <div style="font-size:0.75rem; opacity:0.7; overflow:hidden; text-overflow:ellipsis; white-space:nowrap">${esc(r.detail)}</div>
            </div>
            <span class="item-type">${r.type}</span>
        </div>
    `).join('');
}

window.paletteSelect = (index) => {
    const item = paletteData.results[index];
    if (!item) return;

    togglePalette(false);
    showTab(item.tab);
};

// showTab определён выше (строка ~205) через window.showTab

// Обработчики событий для палитры команд
document.addEventListener('keydown', e => {
    if (e.ctrlKey && e.key === 'k') {
        e.preventDefault();
        togglePalette(true);
    }
    if (e.key === 'Escape' && paletteData.visible) {
        togglePalette(false);
    }
    if (paletteData.visible) {
        if (e.key === 'ArrowDown') {
            e.preventDefault();
            paletteData.selectedIndex = (paletteData.selectedIndex + 1) % paletteData.results.length;
            renderPaletteResults();
        } else if (e.key === 'ArrowUp') {
            e.preventDefault();
            paletteData.selectedIndex = (paletteData.selectedIndex + paletteData.results.length - 1) % paletteData.results.length;
            renderPaletteResults();
        } else if (e.key === 'Enter') {
            e.preventDefault();
            paletteSelect(paletteData.selectedIndex);
        }
    }
});

const palInput = $('paletteInput');
if (palInput) palInput.addEventListener('input', e => showPaletteResults(e.target.value));
const palModal = $('commandPalette');
if (palModal) palModal.addEventListener('click', e => { if (e.target === palModal) togglePalette(false); });

// ===== Слушатель очистки истории =====
const clearHistBtn = $('clearHistoryBtn');
if (clearHistBtn) {
    clearHistBtn.addEventListener('click', () => {
        if (confirm('Очистить журнал критических событий?')) {
            criticalHistory = [];
            localStorage.setItem('onesmonitor_history', '[]');
            renderAll();
            showToast('История очищена', 'info');
        }
    });
}

// ===== Топология (Cluster Map) =====
let network = null;
window.initTopologyGraph = function () {
    const container = $('topologyNetwork');
    if (!container) return;

    const nodes = new vis.DataSet([]);
    const edges = new vis.DataSet([]);

    const servers = new Set();
    const clusters = new Set();

    // 1. Серверы
    allData.serverMetrics.forEach(m => {
        servers.add(m.server);
        nodes.add({ id: `srv:${m.server}`, label: m.server, group: 'server', shape: 'image', image: 'https://img.icons8.com/lights/100/server.png' });
    });

    // 2. Кластеры и процессы
    allData.processes.forEach(p => {
        const cKey = `cls:${p.server}:${p.clusterName}`;
        if (!clusters.has(cKey)) {
            clusters.add(cKey);
            nodes.add({ id: cKey, label: p.clusterName, group: 'cluster', shape: 'image', image: 'https://img.icons8.com/lights/100/flow-chart.png' });
            if (servers.has(p.server)) edges.add({ from: `srv:${p.server}`, to: cKey });
        }

        const pId = `proc:${p.server}:${p.pid}`;
        nodes.add({ id: pId, label: `rphost:${p.pid}`, group: 'process', shape: 'dot', size: 10 });
        edges.add({ from: cKey, to: pId });
    });

    // 3. Базы данных
    allData.databases.forEach(db => {
        const dbId = `db:${db.server}:${db.name}`;
        nodes.add({ id: dbId, label: db.name, group: 'database', shape: 'image', image: 'https://img.icons8.com/lights/100/database.png', color: (db.status ?? 1) === 1 ? null : '#ff4d4f' });

        const cKey = Array.from(clusters).find(ck => ck.includes(db.server));
        if (cKey) edges.add({ from: cKey, to: dbId });
    });

    const data = { nodes, edges };
    const options = {
        groups: {
            server: { color: { background: '#3b82f6', border: '#2563eb' } },
            cluster: { color: { background: '#10b981', border: '#059669' } },
            database: { color: { background: '#f59e0b', border: '#d97706' } }
        },
        physics: { enabled: true, solver: 'forceAtlas2Based', stabilization: { iterations: 150 } },
        interaction: { hover: true, tooltipDelay: 200 }
    };

    if (network) network.destroy();
    network = new vis.Network(container, data, options);
};

// Вспомогательная функция для вкладок (function declaration для hoisting)
function capitalizeFirstLetter(string) {
    if (!string) return '';
    return string.charAt(0).toUpperCase() + string.slice(1);
}

// ===== Инициализация =====
(async () => {
    await initAuth();
    
    // Загрузка начального состояния по HTTP (быстрый старт до подключения SignalR)
    try {
        const r = await fetch('/api/status');
        if (r.ok) {
            const res = await r.json();
            if (res && res.data) {
                console.log("[HTTP] Loaded initial state from /api/status");
                handleFullStatusUpdate(res.data);
            }
        }
    } catch (e) {
        console.error("[HTTP] Failed to load initial status:", e);
    }

    await start();
    setTimeout(initResizableColumns, 1000);
    initScrollButtons();
})();

function initScrollButtons() {
    const topBtn = $('scrollTopBtn');
    const bottomBtn = $('scrollBottomBtn');
    if (!topBtn || !bottomBtn) return;

    window.addEventListener('scroll', () => {
        if (window.scrollY > 300) {
            topBtn.classList.add('visible');
            bottomBtn.classList.add('visible');
        } else {
            topBtn.classList.remove('visible');
            bottomBtn.classList.remove('visible');
        }
    });

    topBtn.addEventListener('click', () => {
        window.scrollTo({ top: 0, behavior: 'smooth' });
    });

    bottomBtn.addEventListener('click', () => {
        window.scrollTo({ top: document.documentElement.scrollHeight, behavior: 'smooth' });
    });
}

// ===== КОНТЕКСТНОЕ МЕНЮ И МИНИ-ФИЛЬТРЫ =====
const ctxMenu = document.createElement('div');
ctxMenu.className = 'context-menu';
ctxMenu.style.display = 'none';
document.body.appendChild(ctxMenu);

document.addEventListener('click', (e) => {
    if (!e.target.closest('.context-menu')) {
        ctxMenu.style.display = 'none';
    }
});

document.addEventListener('contextmenu', (e) => {
    const tr = e.target.closest('.data-table tbody tr');
    if (!tr || tr.classList.contains('group-header')) {
        ctxMenu.style.display = 'none';
        return;
    }

    e.preventDefault();

    const targetTd = e.target.closest('td');
    const targetText = targetTd ? targetTd.innerText.trim() : '';
    const rowText = Array.from(tr.cells).map(td => td.innerText.trim()).join('\t');

    ctxMenu.innerHTML = '';

    if (targetText && targetText !== '—') {
        const btnCell = document.createElement('div');
        btnCell.className = 'context-menu-item';
        btnCell.innerHTML = '<span class="material-symbols-sharp">content_copy</span> Копировать ячейку';
        btnCell.onclick = () => {
            navigator.clipboard.writeText(targetText);
            ctxMenu.style.display = 'none';
        };
        ctxMenu.appendChild(btnCell);
    }

    const btnRow = document.createElement('div');
    btnRow.className = 'context-menu-item';
    btnRow.innerHTML = '<span class="material-symbols-sharp">table_chart</span> Копировать строку';
    btnRow.onclick = () => {
        navigator.clipboard.writeText(rowText);
        ctxMenu.style.display = 'none';
    };
    ctxMenu.appendChild(btnRow);

    ctxMenu.style.display = 'flex';
    ctxMenu.style.left = e.pageX + 'px';
    ctxMenu.style.top = e.pageY + 'px';
});

// Обработка ввода в мини-фильтры
document.addEventListener('input', (e) => {
    if (e.target.classList.contains('col-filter-input')) {
        if (!window.colFilters) window.colFilters = {};
        if (!window.colFilters[activeTab]) window.colFilters[activeTab] = {};

        window.colFilters[activeTab][e.target.dataset.col] = e.target.value.toLowerCase();

        clearTimeout(window._colFilterTimer);
        window._colFilterTimer = setTimeout(() => {
            const colKey = e.target.dataset.col;
            renderAll();

            // Восстановление фокуса
            const activeTable = document.querySelector('.tab-content.active .data-table');
            if (activeTable) {
                const newInp = activeTable.querySelector(`.col-filter-input[data-col="${colKey}"]`);
                if (newInp) {
                    const len = newInp.value.length;
                    newInp.focus();
                    try { newInp.setSelectionRange(len, len); } catch (err) { }
                }
            }
        }, 400);
    }
});

function renderLicenceServers(data) {
    const tb = $('licenceServersBody');
    if (!tb) return;

    updateSortHeaders($('licenceServersTable'));

    const allSvcs = allData.services || [];
    const licenceSvcs = allSvcs.filter(s => isLicenceService(s));

    // Получаем список серверов лицензирования: из данных SignalR или из найденных служб
    const licenceServersList = data.licenceServers;
    const hasExplicitList = Array.isArray(licenceServersList) && licenceServersList.length > 0;

    if (!hasExplicitList && !licenceSvcs.length) {
        tb.innerHTML = `<tr><td colspan="6" style="text-align:center; color:var(--text-muted); padding:2rem;">
            <span class="material-symbols-sharp" style="font-size:2rem; opacity:0.3; display:block; margin-bottom:0.5rem;">vpn_key</span>
            Нет данных по серверам лицензирования
        </td></tr>`;
        return;
    }

    // Группируем licence-службы по серверу
    const svcsByServer = {};
    licenceSvcs.forEach(s => {
        const server = (s.server || '').split(':')[0];
        if (!svcsByServer[server]) svcsByServer[server] = [];
        svcsByServer[server].push(s);
    });

    // Определяем список серверов для отображения
    let serversToRender;
    if (hasExplicitList) {
        serversToRender = licenceServersList;
    } else {
        serversToRender = Object.keys(svcsByServer);
    }

    // Сортируем серверы
    serversToRender = [...serversToRender].sort((a, b) => a.localeCompare(b));

    // Собираем строки таблицы
    const rows = [];
    serversToRender.forEach(server => {
        const svcs = svcsByServer[server];
        if (svcs && svcs.length > 0) {
            // Сортируем службы на сервере
            const sortedSvcs = [...svcs];
            if (sortConfig.key && sortConfig.tab === 'licenceservers') {
                sortedSvcs.sort(window.sortFn);
            } else {
                sortedSvcs.sort((a, b) => {
                    const sa = a.state === 'Running' ? 0 : 1;
                    const sb = b.state === 'Running' ? 0 : 1;
                    if (sa !== sb) return sa - sb;
                    return (a.serviceName || '').localeCompare(b.serviceName || '');
                });
            }

            sortedSvcs.forEach(svc => {
                const isRunning = (svc.state || '') === 'Running';
                const statusBadge = isRunning
                    ? `<span class="status-badge ok"><span class="pulse-dot success" style="width:7px;height:7px;margin-right:6px;"></span>Работает</span>`
                    : `<span class="status-badge error"><span class="pulse-dot error" style="width:7px;height:7px;margin-right:6px;"></span>${svc.state === 'Stopped' || !svc.state ? 'Остановлена' : esc(svc.state)}</span>`;

                const srv = esc(server);
                const sn = esc(svc.serviceName);
                const startBtn = `<button class="action-btn" title="Запустить" onclick="svcControl('${srv}','${sn}','start')" ${isRunning ? 'disabled' : ''}><span class="material-symbols-sharp">play_arrow</span></button>`;
                const stopBtn = `<button class="action-btn" title="Остановить" onclick="svcControl('${srv}','${sn}','stop')" ${!isRunning ? 'disabled' : ''}><span class="material-symbols-sharp">stop</span></button>`;
                const restartBtn = `<button class="action-btn" title="Перезапустить" onclick="svcControl('${srv}','${sn}','restart')"><span class="material-symbols-sharp">sync</span></button>`;

                rows.push(`<tr>
                    <td>${srv}</td>
                    <td><code style="word-break:break-all;">${sn}</code></td>
                    <td>${esc(svc.displayName || '-')}</td>
                    <td>${statusBadge}</td>
                    <td>${svc.pid || '-'}</td>
                    <td><div class="row-actions" style="opacity:1; transform:none; position:static; pointer-events:auto;">${startBtn}${stopBtn}${restartBtn}</div></td>
                </tr>`);
            });
        } else {
            // Сервер есть в списке, но служб лицензирования на нём не найдено
            const srv = esc(server);
            rows.push(`<tr>
                <td>${srv}</td>
                <td colspan="2" style="color:var(--text-muted); font-style:italic;">Службы лицензирования не обнаружены</td>
                <td><span class="status-badge error"><span class="pulse-dot error" style="width:7px;height:7px;margin-right:6px;"></span>Нет данных</span></td>
                <td>-</td>
                <td><div class="row-actions" style="opacity:1; transform:none; position:static; pointer-events:auto;">
                    <button class="action-btn" title="Проверить подключение" onclick="showToast('Сервер ${srv}: проверьте доступность по WMI','warning')"><span class="material-symbols-sharp">network_check</span></button>
                </div></td>
            </tr>`);
        }
    });

    tb.innerHTML = rows.join('');
}

window.svcControl = async function (server, serviceName, action) {
    const labels = { start: 'Запуск', stop: 'Остановка', restart: 'Перезапуск' };
    const csrfCookie = document.cookie.split(';').find(c => c.trim().startsWith('XSRF-TOKEN='));
    const csrfToken = csrfCookie ? decodeURIComponent(csrfCookie.split('=')[1]) : '';
    try {
        const resp = await fetch('/api/services/control', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'X-XSRF-TOKEN': csrfToken },
            body: JSON.stringify({ server, serviceName, action })
        });
        const result = await resp.json().catch(() => ({}));
        showToast(resp.ok ? 'success' : 'error',
            `${labels[action] || action}: ${serviceName}`,
            result.message || (resp.ok ? 'Готово' : `Ошибка ${resp.status}`));
    } catch (err) {
        showToast('error', `${labels[action] || action}: ${serviceName}`, err.message);
    }
};

// ===== [7] ИСТОРИЯ ПЕРЕЗАПУСКОВ СЛУЖБ =====
// Хранилище истории перезапусков (key = "server:serviceName" => [{time, pid}])
const restartHistory = JSON.parse(localStorage.getItem('om_restart_history') || '{}');

// Вызывается из analyzeCriticalProblems при обнаружении перезапуска
function recordRestart(server, serviceName, pid) {
    const key = `${server}:${serviceName}`;
    if (!restartHistory[key]) restartHistory[key] = [];
    restartHistory[key].unshift({ time: new Date().toISOString(), pid: pid || null });
    restartHistory[key] = restartHistory[key].slice(0, 10); // максимум 10
    localStorage.setItem('om_restart_history', JSON.stringify(restartHistory));
}

window.toggleRestartHistory = function (event, key) {
    event.stopPropagation();
    const badge = event.currentTarget;

    // Удалить уже открытый попап
    const existing = document.getElementById('restart-history-popup');
    if (existing) { existing.remove(); if (existing._key === key) return; }

    const history = restartHistory[key] || [];
    const popup = document.createElement('div');
    popup.id = 'restart-history-popup';
    popup._key = key;
    popup.style.cssText = `
        position: fixed;
        background: var(--surface);
        border: 1px solid var(--border);
        border-radius: 10px;
        padding: 10px 14px;
        min-width: 220px;
        z-index: 9999;
        box-shadow: 0 8px 32px rgba(0,0,0,0.4);
        font-size: 0.8rem;
    `;

    if (!history.length) {
        popup.innerHTML = `<div style="opacity:0.5; text-align:center; padding:4px 0">История пуста</div>`;
    } else {
        popup.innerHTML = `
            <div style="font-weight:700; margin-bottom:8px; opacity:0.7; font-size:0.7rem; letter-spacing:.05em; text-transform:uppercase;">
                <span class="material-symbols-sharp" style="margin-right:5px; vertical-align:middle; font-size:1rem">history</span>Последние перезапуски
            </div>` +
            history.slice(0, 5).map((r, i) => {
                const d = new Date(r.time);
                const fmt = d.toLocaleString('ru-RU', { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit' });
                return `<div style="padding:4px 0; border-bottom:1px solid var(--border); opacity:${1 - i * 0.12}">
                    <span class="material-symbols-sharp" style="margin-right:5px; opacity:0.4; vertical-align:middle; font-size:0.9rem">schedule</span>${fmt}
                    ${r.pid ? `<span style="margin-left:8px; opacity:0.4; font-size:0.72rem; font-family:monospace">PID ${r.pid}</span>` : ''}
                </div>`;
            }).join('');
    }

    document.body.appendChild(popup);

    // Позиционирование относительно бейджа
    const rect = badge.getBoundingClientRect();
    const popupH = 180;
    const top = rect.bottom + 4 + popupH > window.innerHeight
        ? rect.top - popupH - 4
        : rect.bottom + 4;
    popup.style.left = Math.min(rect.left, window.innerWidth - 240) + 'px';
    popup.style.top = top + 'px';

    // Закрытие при клике вне попапа
    setTimeout(() => {
        const handler = (e) => { if (!popup.contains(e.target)) { popup.remove(); document.removeEventListener('click', handler); } };
        document.addEventListener('click', handler);
    }, 10);
};

// Перехватываем перезапуски при анализе проблем — подключаем к существующей логике
const _origAnalyze = window.__analyzeCriticalProblemsHook;
// Патчим запись при обнаружении перезапуска
const _origNormData = typeof normData !== 'undefined' ? normData : null;

// Вместо патчинга — обновляем историю при получении данных SignalR:
const _origUpdateData = window._updateDataHook || (() => { });
connection.on('__RestartTrack__', () => { }); // placeholder

// Подписываемся на обновление данных для записи истории
const __origOnSignalR = connection.methods?.updateFullStatus;

// Интегрируем с существующим UpdateFullStatus обработчиком:
// При каждом цикле — если svc.restarted && pid — записываем в историю
function updateRestartHistoryFromData(services) {
    if (!Array.isArray(services)) return;
    services.forEach(svc => {
        if (svc.restarted) {
            recordRestart(svc.server, svc.serviceName, svc.pid);
        }
    });
}

// ===== [10] КАРТОЧКИ-МЕТРИКИ ВКЛАДКИ СЕРВЕРА ЛИЦЕНЗИРОВАНИЯ =====
const _origRenderLicenceServers = typeof renderLicenceServers !== 'undefined' ? renderLicenceServers : null;

function renderLicenceServersStats(container) {
    if (!container) return;
    const allSvcs = allData.services || [];
    const licenceSvcs = allSvcs.filter(s => isLicenceService(s));

    // Уникальные серверы
    const servers = [...new Set(licenceSvcs.map(s => s.server).filter(Boolean))];
    const totalSvcs = licenceSvcs.length;
    const runningSvcs = licenceSvcs.filter(s => s.state === 'Running').length;
    const stoppedSvcs = totalSvcs - runningSvcs;

    // Серверы, у которых ХОТЯ БЫ одна служба не запущена
    const problemServers = new Set(licenceSvcs.filter(s => s.state !== 'Running').map(s => s.server)).size;

    container.innerHTML = `
        <div style="display:flex; gap:1rem; flex-wrap:wrap; margin-bottom:1.5rem;">
            <div class="metric-card" style="flex:1; min-width:140px; padding:1rem 1.25rem; display:flex; align-items:center; gap:12px;">
                <div style="width:38px; height:38px; border-radius:10px; background:rgba(99,102,241,0.15); display:flex; align-items:center; justify-content:center; flex-shrink:0;">
                    <span class="material-symbols-sharp" style="color:var(--accent)">dns</span>
                </div>
                <div><div style="font-size:1.5rem; font-weight:800; line-height:1">${servers.length}</div><div style="font-size:0.72rem; opacity:0.55; margin-top:2px">Серверов</div></div>
            </div>
            <div class="metric-card" style="flex:1; min-width:140px; padding:1rem 1.25rem; display:flex; align-items:center; gap:12px;">
                <div style="width:38px; height:38px; border-radius:10px; background:rgba(34,197,94,0.13); display:flex; align-items:center; justify-content:center; flex-shrink:0;">
                    <span class="material-symbols-sharp" style="color:#22c55e">play_circle</span>
                </div>
                <div><div style="font-size:1.5rem; font-weight:800; line-height:1; color:#22c55e">${runningSvcs}</div><div style="font-size:0.72rem; opacity:0.55; margin-top:2px">Служб запущено</div></div>
            </div>
            <div class="metric-card" style="flex:1; min-width:140px; padding:1rem 1.25rem; display:flex; align-items:center; gap:12px; ${stoppedSvcs > 0 ? 'border-color:rgba(239,68,68,0.3)' : ''}">
                <div style="width:38px; height:38px; border-radius:10px; background:rgba(239,68,68,0.12); display:flex; align-items:center; justify-content:center; flex-shrink:0;">
                    <span class="material-symbols-sharp" style="color:#ef4444">stop_circle</span>
                </div>
                <div><div style="font-size:1.5rem; font-weight:800; line-height:1; color:${stoppedSvcs > 0 ? '#ef4444' : 'inherit'}">${stoppedSvcs}</div><div style="font-size:0.72rem; opacity:0.55; margin-top:2px">Служб остановлено</div></div>
            </div>
            ${problemServers > 0 ? `
            <div class="metric-card" style="flex:1; min-width:140px; padding:1rem 1.25rem; display:flex; align-items:center; gap:12px; border-color:rgba(239,68,68,0.3);">
                <div style="width:38px; height:38px; border-radius:10px; background:rgba(239,68,68,0.12); display:flex; align-items:center; justify-content:center; flex-shrink:0;">
                    <span class="material-symbols-sharp" style="color:#ef4444">warning</span>
                </div>
                <div><div style="font-size:1.5rem; font-weight:800; line-height:1; color:#ef4444">${problemServers}</div><div style="font-size:0.72rem; opacity:0.55; margin-top:2px">Серверов с проблемами</div></div>
            </div>` : ''}
        </div>
    `;
}

// Патчим renderLicenceServers для интеграции карточек и записи истории
const _baseLicenceRender = renderLicenceServers;
window.renderLicenceServers = function (data) {
    updateRestartHistoryFromData(allData.services || []);

    const statsEl = document.getElementById('licenceServersStats');
    if (statsEl) renderLicenceServersStats(statsEl);

    _baseLicenceRender(data);
};

// ================================================================
// ===== [2] ТРЕНДОВЫЕ СТРЕЛКИ CPU/RAM НА СЕРВЕРАХ ===============
// ================================================================
const metricsHistory = {}; // { 'server': [{cpu, ram, ts}] }
const HISTORY_DEPTH = 10;

function recordMetrics(server, cpu, ram) {
    if (!server) return;
    if (!metricsHistory[server]) metricsHistory[server] = [];
    metricsHistory[server].push({ cpu: cpu || 0, ram: ram || 0, ts: Date.now() });
    if (metricsHistory[server].length > HISTORY_DEPTH) metricsHistory[server].shift();
}

function getTrend(server, field) {
    const hist = metricsHistory[server];
    if (!hist || hist.length < 3) return '';
    const last = hist[hist.length - 1][field];
    const prev = hist[hist.length - 3][field];
    const delta = last - prev;
    if (delta > 3) return '<span style="color:#ef4444;font-size:0.65rem;margin-left:3px" title="Растёт">▲</span>';
    if (delta < -3) return '<span style="color:#22c55e;font-size:0.65rem;margin-left:3px" title="Снижается">▼</span>';
    return '<span style="color:var(--text-muted);font-size:0.65rem;margin-left:3px">→</span>';
}

// Перехватываем renderServers для записи истории
const _origRenderServers = renderServers;
renderServers = function (data) {
    (data.serverMetrics || []).forEach(m => {
        const cpu = Math.round(m.cpuLoad || 0);
        const ram = m.totalRamMb > 0 ? Math.round(((m.totalRamMb - m.freeRamMb) / m.totalRamMb) * 100) : 0;
        recordMetrics(m.server, cpu, ram);
    });
    _origRenderServers(data);
};

// Патчим строки CPU/RAM в renderServers: добавляем тренд через MutationObserver
// Инжектируем через постпроцессинг DOM:
function injectTrends() {
    const cards = document.querySelectorAll('.server-card[data-server]');
    cards.forEach(card => {
        const server = card.dataset.server;
        if (!server) return;
        card.querySelectorAll('.res-label').forEach(label => {
            const text = label.textContent || '';
            if (text.includes('CPU') && !card.querySelector('.cpu-trend')) {
                const trendEl = document.createElement('span');
                trendEl.className = 'cpu-trend';
                trendEl.innerHTML = getTrend(server, 'cpu');
                label.appendChild(trendEl);
            }
            if (text.includes('RAM') && !card.querySelector('.ram-trend')) {
                const trendEl = document.createElement('span');
                trendEl.className = 'ram-trend';
                trendEl.innerHTML = getTrend(server, 'ram');
                label.appendChild(trendEl);
            }
        });
    });
}

// Вызываем injectTrends после каждого renderServers
const _origRenderServers2 = renderServers;
renderServers = function (data) {
    _origRenderServers2(data);
    requestAnimationFrame(injectTrends);
};





// ================================================================
// ===== [3] ВРЕМЕННАЯ ШКАЛА БЛОКИРОВОК ===========================
// ================================================================


// ================================================================
// ===== [10] XLSX ЭКСПОРТ ========================================
// ================================================================
function exportXLSX(tableId, filename) {
    if (typeof XLSX === 'undefined') {
        showToast('SheetJS не загружен, используйте CSV', 'warn');
        return;
    }
    const table = document.getElementById(tableId);
    if (!table) { showToast('Таблица не найдена', 'warn'); return; }

    // Извлекаем данные из DOM таблицы (пропускаем group-header строки)
    const rows = [];
    const headers = [];
    table.querySelectorAll('thead th').forEach(th => {
        headers.push(th.textContent.trim().replace(/[\u00a0▲▼→↑↓]/g, '').trim());
    });
    rows.push(headers);

    table.querySelectorAll('tbody tr:not(.group-header)').forEach(tr => {
        const cells = [];
        tr.querySelectorAll('td').forEach(td => {
            // Очищаем от кнопок и значков, берём только текст
            const clone = td.cloneNode(true);
            clone.querySelectorAll('button, svg, .row-actions, .pin-btn').forEach(el => el.remove());
            cells.push(clone.textContent.trim().replace(/\s+/g, ' '));
        });
        if (cells.some(c => c.trim())) rows.push(cells);
    });

    const ws = XLSX.utils.aoa_to_sheet(rows);

    // Авто-ширина колонок
    const colWidths = headers.map((h, i) => {
        const max = Math.max(h.length, ...rows.slice(1).map(r => (r[i] || '').length));
        return { wch: Math.min(max + 2, 50) };
    });
    ws['!cols'] = colWidths;

    // Стиль заголовка (если поддерживается)
    const wb = XLSX.utils.book_new();
    XLSX.utils.book_append_sheet(wb, ws, 'Данные');
    XLSX.writeFile(wb, `onesmonitor_${filename}_${new Date().toISOString().slice(0, 10)}.xlsx`);
}

window.exportXLSX = exportXLSX;

// ================================================================
// ===== [11] HEALTH SCORE TIMELINE (client-side accumulation) ====
// ================================================================
const HEALTH_HISTORY_KEY = 'onesmonitor_health_history';
const HEALTH_HISTORY_MAX = 120; // Храним не более 120 точек (~2 часа при таймере раз в минуту)
let _clientHealthHistory = JSON.parse(localStorage.getItem(HEALTH_HISTORY_KEY) || '[]');

function renderHealthChart(history) {
    const line = document.getElementById('healthTimelineLine');
    const area = document.getElementById('healthTimelineArea');
    const label = document.getElementById('healthTimelineLabel');
    if (!line || !area) return;

    if (!history || history.length < 2) {
        if (label) label.textContent = 'Накапливается история...';
        return;
    }

    const W = 240, H = 40, pad = 2;
    const n = history.length;

    const pts = history.map((h, i) => {
        const x = pad + (i / (n - 1)) * (W - pad * 2);
        const y = H - pad - ((h.score / 100) * (H - pad * 2));
        return `${x.toFixed(1)},${y.toFixed(1)}`;
    });

    const minScore = Math.min(...history.map(h => h.score));
    const strokeColor = minScore < 50 ? 'var(--error)' : minScore < 80 ? 'var(--warning)' : 'var(--success)';
    line.setAttribute('stroke', strokeColor);
    line.setAttribute('points', pts.join(' '));

    const firstPt = pts[0].split(',');
    const lastPt = pts[n - 1].split(',');
    const areaPts = [`${firstPt[0]},${H}`, ...pts, `${lastPt[0]},${H}`].join(' ');
    area.setAttribute('points', areaPts);

    const gradStop = document.querySelector('#htGradient stop');
    if (gradStop) gradStop.setAttribute('stop-color', strokeColor);

    if (label && history.length > 1) {
        const first = new Date(history[0].t);
        const last = new Date(history[history.length - 1].t);
        const diffMin = Math.round((last - first) / 60000);
        label.textContent = `История: ${diffMin} мин (${history.length} точек)`;
    }
}
window.renderHealthChart = renderHealthChart;

// Патчим updateStats чтобы накапливать историю на клиенте
const _origUpdateStats = updateStats;
updateStats = function (data) {
    _origUpdateStats(data);

    // Считаем текущее значение health score из DOM
    const scoreEl = document.getElementById('healthValue');
    const score = scoreEl ? (parseInt(scoreEl.textContent) || 0) : 0;

    _clientHealthHistory.push({ score, t: Date.now() });
    if (_clientHealthHistory.length > HEALTH_HISTORY_MAX) _clientHealthHistory.shift();
    localStorage.setItem(HEALTH_HISTORY_KEY, JSON.stringify(_clientHealthHistory));

    renderHealthChart(_clientHealthHistory);
};


// ================================================================
// ===== [12] LIGHT / DARK THEME ==================================
// ================================================================
(function initTheme() {
    const saved = localStorage.getItem('onesmonitor_theme') || 'dark';
    document.documentElement.setAttribute('data-theme', saved);
})();


// ================================================================
// ===== [13] MODAL: СЕССИИ БАЗЫ ДАННЫХ ===========================
// ================================================================
function showDbSessions(dbName) {
    const sessions = (allData.sessions || []).filter(s =>
        (s.infoBaseName || '').toLowerCase() === dbName.toLowerCase()
    );

    const existing = document.getElementById('dbSessionsOverlay');
    if (existing) {
        existing.remove();
        document.body.classList.remove('modal-open');
    }

    const overlay = document.createElement('div');
    overlay.id = 'dbSessionsOverlay';
    overlay.className = 'db-sessions-overlay';
    document.body.classList.add('modal-open');

    overlay.innerHTML = `
        <div class="db-sessions-modal" tabindex="-1">
            <div class="db-sessions-modal-header">
                <h3><span class="material-symbols-sharp" style="vertical-align:middle; margin-right:8px">groups</span> Сессии базы: <span style="color:var(--accent)">${esc(dbName)}</span>
                    <span style="margin-left:8px;font-size:0.78rem;opacity:0.5">(${sessions.length} сессий)</span>
                </h3>
                <button class="modal-close-btn" onclick="closeDbSessions()">
                    <span class="material-symbols-sharp">close</span>
                </button>
            </div>
            <div class="db-sessions-modal-body">
                ${sessions.length === 0
            ? '<p style="text-align:center;opacity:0.5;padding:24px">Нет активных сессий</p>'
            : `<table>
                        <thead><tr>
                            <th>#</th><th>Пользователь</th><th>Приложение</th>
                            <th>Сервер</th><th>Начало</th><th>Статус</th>
                        </tr></thead>
                        <tbody>${sessions.map((s, i) => `<tr>
                            <td style="opacity:0.5;font-size:0.75rem">${i + 1}</td>
                            <td>${esc(s.userName || '—')}</td>
                            <td style="font-size:0.75rem;opacity:0.8">${esc(s.appId || '—')}</td>
                            <td style="font-size:0.75rem">${esc(s.host || s.server || '—')}</td>
                            <td style="font-size:0.72rem;opacity:0.7">${fmtDateTime(s.startedAt)}</td>
                            <td><span class="status-badge ${s.blocked ? 'error' : 'ok'}" style="font-size:0.65rem">${s.blocked ? 'Заблокирована' : 'Активна'}</span></td>
                        </tr>`).join('')}</tbody>
                    </table>`
        }
            </div>
        </div>`;

    window.closeDbSessions = () => {
        overlay.remove();
        document.body.classList.remove('modal-open');
        window.removeEventListener('keydown', handleKeyNav);
    };

    const handleKeyNav = (e) => {
        const body = overlay.querySelector('.db-sessions-modal-body');
        if (!body) return;

        const scrollStep = 40;
        const pageStep = body.clientHeight * 0.8;

        switch (e.key) {
            case 'ArrowDown': body.scrollTop += scrollStep; break;
            case 'ArrowUp': body.scrollTop -= scrollStep; break;
            case 'PageDown': body.scrollTop += pageStep; break;
            case 'PageUp': body.scrollTop -= pageStep; break;
            case 'Home': body.scrollTop = 0; break;
            case 'End': body.scrollTop = body.scrollHeight; break;
            case 'Escape': closeDbSessions(); break;
            default: return;
        }
        e.preventDefault();
    };

    window.addEventListener('keydown', handleKeyNav);
    overlay.addEventListener('click', e => { if (e.target === overlay) closeDbSessions(); });
    document.body.appendChild(overlay);
    overlay.querySelector('.db-sessions-modal').focus();
}
window.showDbSessions = showDbSessions;

// Патчим renderAnalytics: делаем строки "Топ баз" кликабельными
const _origRenderAnalytics = renderAnalytics;
renderAnalytics = function (data) {
    _origRenderAnalytics(data);
    const topBasesBox = document.getElementById('topBasesList');
    if (!topBasesBox) return;
    topBasesBox.querySelectorAll('[data-dbname]').forEach(el => {
        el.style.cursor = 'pointer';
        el.addEventListener('click', () => showDbSessions(el.dataset.dbname));
    });
};

// ================================================================
// ===== [14] ПЕРЕЗАПУСК СЛУЖБЫ 1С + ОЧИСТКА КЭША ================
// ================================================================
function restartServiceClean(host, serviceName, displayLabel) {
    // Удаляем предыдущий оверлей
    const existing = document.getElementById('restartCleanOverlay');
    if (existing) existing.remove();

    const overlay = document.createElement('div');
    overlay.id = 'restartCleanOverlay';
    overlay.className = 'db-sessions-overlay';
    overlay.innerHTML = `
        <div class="db-sessions-modal">
            <div class="db-sessions-modal-header">
                <h3><i class="fas fa-broom" style="color:var(--warning)"></i> Перезапуск с очисткой</h3>
                <button class="modal-close-btn" id="rcCloseBtn"><i class="fas fa-times"></i></button>
            </div>
            <div class="db-sessions-modal-body" style="padding:20px">
                <div id="rcConfirm">
                    <p><strong>Служба:</strong> ${esc(displayLabel)}</p>
                    <p><strong>Сервер:</strong> ${esc(host)}</p>
                    <p style="margin-top:12px;padding:10px;border-radius:8px;background:rgba(239,68,68,0.08);color:var(--error);font-size:0.85rem">
                        <span class="material-symbols-sharp">warning</span>
                        Служба будет остановлена, процесс завершён, серверный кэш (snccntx, STT, CN) и Temp удалены, затем служба перезапущена.
                    </p>
                    <div style="display:flex;gap:10px;margin-top:16px;justify-content:flex-end">
                        <button class="action-btn" style="padding:8px 16px;font-size:0.85rem" id="rcCancelBtn">Отмена</button>
                        <button class="action-btn" style="padding:8px 16px;font-size:0.85rem;background:var(--warning);color:#000;font-weight:600" id="rcExecBtn">
                            <i class="fas fa-broom"></i> Выполнить
                        </button>
                    </div>
                </div>
                <div id="rcProgress" style="display:none">
                    <div style="display:flex;align-items:center;gap:10px;margin-bottom:16px">
                        <i class="fas fa-circle-notch fa-spin" id="rcSpinner" style="font-size:1.2rem;color:var(--accent)"></i>
                        <span id="rcStatusText" style="font-weight:600">Выполняется перезапуск...</span>
                    </div>
                    <div id="rcLog" style="max-height:350px;overflow-y:auto;font-family:'JetBrains Mono',monospace;font-size:0.78rem;line-height:1.8;padding:12px;border-radius:8px;background:rgba(0,0,0,0.15)">
                    </div>
                    <div id="rcResult" style="margin-top:12px;display:none"></div>
                </div>
            </div>
        </div>`;

    overlay.querySelector('#rcCloseBtn').onclick = () => overlay.remove();
    overlay.querySelector('#rcCancelBtn').onclick = () => overlay.remove();
    overlay.addEventListener('click', e => { if (e.target === overlay) overlay.remove(); });

    overlay.querySelector('#rcExecBtn').onclick = async () => {
        // Скрываем подтверждение, показываем прогресс
        overlay.querySelector('#rcConfirm').style.display = 'none';
        overlay.querySelector('#rcProgress').style.display = 'block';
        const logDiv = overlay.querySelector('#rcLog');

        const addLog = (msg, color) => {
            const line = document.createElement('div');
            line.innerHTML = msg;
            if (color) line.style.color = color;
            logDiv.appendChild(line);
            logDiv.scrollTop = logDiv.scrollHeight;
        };

        addLog(`⏱ ${new Date().toLocaleTimeString()} — Отправка запроса на ${esc(host)}...`);

        try {
            const token = getCsrfToken();
            const resp = await fetch('/api/services/restart-clean', {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/json',
                    'X-XSRF-TOKEN': token
                },
                body: JSON.stringify({ host, serviceName })
            });

            const data = await resp.json();

            // Выводим лог
            (data.log || []).forEach(l => {
                const isErr = l.includes('⚠') || l.includes('FATAL') || l.includes('✗');
                const isOk = l.includes('✓') || l.includes('Удалён') || l.includes('очищена');
                addLog(l, isErr ? 'var(--error)' : isOk ? 'var(--success)' : null);
            });

            // Результат
            const spinner = overlay.querySelector('#rcSpinner');
            const statusText = overlay.querySelector('#rcStatusText');
            spinner.className = data.success ? 'material-symbols-sharp success-color' : 'material-symbols-sharp error-color';
            spinner.textContent = data.success ? 'check_circle' : 'cancel';
            spinner.style.color = data.success ? 'var(--success)' : 'var(--error)';
            statusText.textContent = data.success
                ? `Служба «${esc(displayLabel)}» успешно перезапущена на ${esc(host)}`
                : `Ошибка перезапуска службы «${esc(displayLabel)}» на ${esc(host)}`;
            statusText.style.color = data.success ? 'var(--success)' : 'var(--error)';

            const resultDiv = overlay.querySelector('#rcResult');
            resultDiv.style.display = 'block';
            resultDiv.innerHTML = `
                <div style="display:flex;gap:12px;align-items:center;font-size:0.8rem;flex-wrap:wrap">
                    <span><strong>Время:</strong> ${(data.totalMs / 1000).toFixed(1)}с</span>
                    <span><strong>Удалено путей:</strong> ${(data.deletedPaths || []).length}</span>
                </div>`;

            // Обновляем данные мониторинга
            if (window.forceRefresh) window.forceRefresh();
        } catch (e) {
            addLog(`[ERROR] ${e.message}`, 'var(--error)');
            const spinner = overlay.querySelector('#rcSpinner');
            spinner.className = 'material-symbols-sharp error-color';
            spinner.textContent = 'cancel';
            spinner.style.color = 'var(--error)';
            overlay.querySelector('#rcStatusText').textContent = 'Ошибка выполнения';
        }
    };

    document.body.appendChild(overlay);
}
window.restartServiceClean = restartServiceClean;

// ================================================================
// ===== AUDIT LOG —  Журнал действий =============================
// ================================================================
let _auditAllEntries = [];

async function loadAuditLog() {
    const tb = document.getElementById('auditTableBody');
    if (!tb) return;
    tb.innerHTML = '<tr><td colspan="5" class="empty-state"><span class="material-symbols-sharp">sync rotating</span> Загрузка...</td></tr>';
    try {
        const resp = await fetch('/api/audit/logs?count=500');
        if (!resp.ok) throw new Error('Failed to load audit logs');
        _auditAllEntries = await resp.json();
        filterAuditLog();
    } catch (e) {
        tb.innerHTML = `<tr><td colspan="5" class="empty-state"><span class="material-symbols-sharp" style="color:var(--error)">error</span> Ошибка загрузки: ${e.message}</td></tr>`;
    }
}

function filterAuditLog() {
    const tb = document.getElementById('auditTableBody');
    if (!tb) return;
    const fUser = (document.getElementById('auditFilterUser')?.value || '').toLowerCase();
    const fAction = (document.getElementById('auditFilterAction')?.value || '').toLowerCase();
    const fTarget = (document.getElementById('auditFilterTarget')?.value || '').toLowerCase();
    const fResult = (document.getElementById('auditFilterResult')?.value || '');

    const filtered = _auditAllEntries.filter(e =>
        (!fUser || (e.user || '').toLowerCase().includes(fUser)) &&
        (!fAction || (e.action || '').toLowerCase().includes(fAction)) &&
        (!fTarget || (e.target || '').toLowerCase().includes(fTarget)) &&
        (!fResult || (e.result || '').startsWith(fResult))
    );

    if (filtered.length === 0) {
        tb.innerHTML = '<tr><td colspan="5" class="empty-state"><span class="material-symbols-sharp">search</span> Нет записей</td></tr>';
        return;
    }

    function auditBadgeClass(action) {
        const a = (action || '').toLowerCase();
        if (a.includes('service')) return 'service';
        if (a.includes('database') || a.includes('db')) return 'database';
        if (a.includes('session') || a.includes('kick')) return 'session';
        if (a.includes('error')) return 'error';
        return 'other';
    }

    const LOCAL_OFFSET = 3 * 60; // UTC+3
    tb.innerHTML = filtered.map(e => {
        const dt = new Date(e.timestamp);
        const local = new Date(dt.getTime() + LOCAL_OFFSET * 60000);
        const ts = local.toLocaleString('ru-RU', { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit' });
        const isOk = (e.result || '').startsWith('Success');
        const resultBadge = `<span class="status-badge ${isOk ? 'ok' : 'error'}">${isOk ? 'Успех' : e.result}</span>`;
        const cls = auditBadgeClass(e.action);
        const actionBadge = `<span class="audit-action-badge ${cls}">${e.action || ''}</span>`;
        return `<tr>
            <td style="font-family:'JetBrains Mono',monospace;font-size:0.78rem;opacity:0.8;white-space:nowrap">${ts}</td>
            <td style="font-weight:600">${e.user || '—'}</td>
            <td>${actionBadge}</td>
            <td style="font-size:0.82rem;color:var(--text-muted)">${e.target || ''}</td>
            <td>${resultBadge}</td>
        </tr>`;
    }).join('');
}

// ================================================================
// ===== SERVICE RESTART HISTORY ==================================
// ================================================================

function openRestartHistoryModal() {
    const modal = document.getElementById('restartHistoryModal');
    if (modal) {
        modal.classList.add('active');
        fetchRestartHistory();
    }
}

function closeRestartHistoryModal() {
    const modal = document.getElementById('restartHistoryModal');
    if (modal) {
        modal.classList.remove('active');
    }
}

async function fetchRestartHistory() {
    const tb = document.getElementById('restartHistoryBody');
    if (!tb) return;
    tb.innerHTML = '<tr><td colspan="6" class="empty-state"><span class="material-symbols-sharp">sync rotating</span> Загрузка...</td></tr>';

    try {
        const resp = await fetch('/api/services/restart-history');
        if (!resp.ok) throw new Error('Failed to load history');

        const data = await resp.json();

        if (!data || data.length === 0) {
            tb.innerHTML = '<tr><td colspan="6" class="empty-state"><span class="material-symbols-sharp">info</span> Записей истории нет</td></tr>';
            return;
        }

        const LOCAL_OFFSET = 3 * 60; // UTC+3
        tb.innerHTML = data.map(e => {
            const dt = new Date(e.startTime);
            const local = new Date(dt.getTime() + LOCAL_OFFSET * 60000);
            const ts = local.toLocaleString('ru-RU', { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit' });

            const isOk = (e.result || '').startsWith('Success') || (e.result || '').startsWith('Error code: 0');
            const resultBadge = `<span class="status-badge ${isOk ? 'ok' : 'error'}">${isOk ? 'Успех' : esc(e.result)}</span>`;

            let actionText = 'Unknown';
            if ((e.action || '').toLowerCase() === 'start') actionText = 'Старт';
            if ((e.action || '').toLowerCase() === 'stop') actionText = 'Стоп';
            if ((e.action || '').toLowerCase() === 'restart') actionText = 'Рестарт';

            return `<tr>
                <td style="font-family:'JetBrains Mono',monospace;font-size:0.75rem;opacity:0.8;white-space:nowrap">${ts}</td>
                <td style="font-weight:600">${esc(e.startedBy || '—')}</td>
                <td><span class="audit-action-badge service">${actionText}</span></td>
                <td style="font-size:0.8rem;color:var(--text-muted)">${esc(e.server || '')}</td>
                <td style="font-size:0.8rem">${esc(e.serviceName || '')}</td>
                <td>${resultBadge}</td>
            </tr>`;
        }).join('');
    } catch (e) {
        tb.innerHTML = `<tr><td colspan="6" class="empty-state"><span class="material-symbols-sharp" style="color:var(--error)">error</span> Ошибка: ${e.message}</td></tr>`;
    }
}



// Глобальная функция переключения вкладок
window.switchTab = function (tabId) {
    if (!tabId || !hasTab(tabId)) return;

    // Сброс pulse на старом бейдже
    if (activeTab) {
        $(`badge${getBadgeId(activeTab)}`)?.classList.remove('pulse');
    }

    // Очистка интервала обновления логов при переключении с вкладки логов
    if (activeTab === 'logs') {
        clearInterval(logsInterval);
    }

    activeTab = tabId;

    document.querySelectorAll('.nav-item').forEach(b => {
        b.classList.toggle('active', b.dataset.tab === tabId);
    });

    document.querySelectorAll('.tab-content').forEach(c => {
        c.classList.remove('active');
        c.style.display = 'none';
        c.style.transform = 'none';
        c.style.opacity = '1';
    });

    const target = $(`tab-${tabId}`);
    if (target) {
        target.classList.add('active');
        target.style.display = 'block';
        if (tabId === 'topology') initTopologyGraph();
        if (tabId === 'audit') loadAuditLog();
        if (tabId === 'logs') {
            fetchLogs();
            logsInterval = setInterval(fetchLogs, 5000);
        }
    }

    renderAll();
    window.scrollTo({ top: 0, behavior: 'instant' });
};

window.loadAuditLog = loadAuditLog;
window.filterAuditLog = filterAuditLog;
window.openRestartHistoryModal = openRestartHistoryModal;
window.closeRestartHistoryModal = closeRestartHistoryModal;

// ===== Anomaly Slide-Out Drawer (глобальные функции) =====
window.showAnomalyModal = function (dbName) {
    const drawer = document.getElementById('anomalyDrawer');
    const overlay = document.getElementById('anomalyDrawerOverlay');
    const title = $('anomalyModalTitle');
    const body = $('anomalyModalBody');
    if (!drawer || !body) return;

    // Собираем ВСЕ сессии этой базы
    const dbSessions = allData.sessions.filter(s => (s.infoBaseName || '').toLowerCase() === dbName.toLowerCase());
    
    // Заголовок в стиле Скриншота 2, но с правильным текстом
    title.innerHTML = `
        <span class="material-symbols-sharp" style="color:var(--text-muted)">group</span>
        <span style="font-weight:600; font-size:1.15rem">Аномальные пользователи: <span style="color:var(--accent)">${esc(dbName)}</span></span>
    `;

    // Группировка пользователей
    const userGroups = {};
    dbSessions.forEach(s => {
        const u = s.userName || 'Неизвестный';
        if (!userGroups[u]) userGroups[u] = [];
        userGroups[u].push(s);
    });

    // Оставляем только АНОМАЛЬНЫХ: строго БОЛЬШЕ 5
    const anomalousUsers = Object.entries(userGroups).filter(([_, sessions]) => sessions.length > 5);
    
    // Сортировка (кто больше нагружает - тот выше)
    anomalousUsers.sort((a, b) => b[1].length - a[1].length);

    if (anomalousUsers.length === 0) {
        body.innerHTML = '<div class="feed-empty-state"><span class="material-symbols-sharp">check_circle</span><p>Нет пользователей с аномальной активностью (>5 сессий).</p></div>';
    } else {
        // Формируем плоский список сессий только для аномальных пользователей
        let anomalousSessions = [];
        anomalousUsers.forEach(([_, sessions]) => {
            const sortedGroup = sessions.sort((a, b) => {
                if (!a.startedAt) return 1;
                if (!b.startedAt) return -1;
                return new Date(b.startedAt) - new Date(a.startedAt); // новые сверху
            });
            anomalousSessions = anomalousSessions.concat(sortedGroup);
        });

        // Единая таблица как на скрине 2 / скрине 4
        body.innerHTML = `
            <table class="data-table" style="width: 100%; border-collapse: collapse;">
                <thead>
                    <tr>
                        <th style="font-size:0.75rem; color:var(--text-muted); text-align:left; padding:8px; border-bottom:1px solid rgba(255,255,255,0.1)">#</th>
                        <th style="font-size:0.75rem; color:var(--text-muted); text-align:left; padding:8px; border-bottom:1px solid rgba(255,255,255,0.1)">ПОЛЬЗОВАТЕЛЬ</th>
                        <th style="font-size:0.75rem; color:var(--text-muted); text-align:left; padding:8px; border-bottom:1px solid rgba(255,255,255,0.1)">СЕАНС</th>
                        <th style="font-size:0.75rem; color:var(--text-muted); text-align:left; padding:8px; border-bottom:1px solid rgba(255,255,255,0.1)">ПРИЛОЖЕНИЕ</th>
                        <th style="font-size:0.75rem; color:var(--text-muted); text-align:left; padding:8px; border-bottom:1px solid rgba(255,255,255,0.1)">СЕРВЕР</th>
                        <th style="font-size:0.75rem; color:var(--text-muted); text-align:left; padding:8px; border-bottom:1px solid rgba(255,255,255,0.1)">PID</th>
                        <th style="font-size:0.75rem; color:var(--text-muted); text-align:left; padding:8px; border-bottom:1px solid rgba(255,255,255,0.1)">НАЧАЛО СЕАНСА</th>
                        <th style="font-size:0.75rem; color:var(--text-muted); text-align:left; padding:8px; border-bottom:1px solid rgba(255,255,255,0.1)">СТАТУС</th>
                        <th style="width:40px; border-bottom:1px solid rgba(255,255,255,0.1)"></th>
                    </tr>
                </thead>
                <tbody>
                    ${anomalousSessions.map((s, index) => {
                        const appName = ({
                            '1CV8': 'Толстый клиент',
                            '1CV8C': 'Тонкий клиент',
                            'WebClient': 'Веб-клиент',
                            'Designer': 'Конфигуратор',
                            'COMConnection': 'COM',
                            'BackgroundJob': 'BackgroundJob',
                            'WSConnection': 'Веб-сервис',
                            'HTTPServiceConnection': 'HTTP-сервис'
                        })[s.appId] || s.appId || '—';
                        
                        let timeStr = '—';
                        if (s.startedAt) {
                            const d = new Date(s.startedAt);
                            timeStr = d.toLocaleString('ru-RU', { day: '2-digit', month: '2-digit', hour:'2-digit', minute:'2-digit' });
                        }
                        
                        return `<tr style="border-bottom: 1px solid rgba(255,255,255,0.05)">
                            <td style="padding: 10px 8px; font-size:0.85rem; color:var(--text-muted)">${index + 1}</td>
                            <td style="padding: 10px 8px;"><span style="font-size:0.85rem; font-weight:400; color:var(--text)">${esc(s.userName || '—')}</span></td>
                            <td style="padding: 10px 8px;"><span style="font-family:'JetBrains Mono',monospace; font-size:0.85rem; color:var(--accent); font-weight:600">${esc(s.sessionId || '—')}</span></td>
                            <td style="padding: 10px 8px;"><span style="font-size:0.85rem; color:var(--text-muted)">${esc(appName)}</span></td>
                            <td style="padding: 10px 8px;"><span style="font-size:0.85rem; color:var(--text-muted)">${esc(s.host || '—')}</span></td>
                            <td style="padding: 10px 8px;"><span style="font-family:'JetBrains Mono',monospace; font-size:0.85rem; color:var(--text-muted)">${esc(s.connectionPid || '—')}</span></td>
                            <td style="padding: 10px 8px;"><span style="font-family:'JetBrains Mono',monospace; font-size:0.85rem; color:var(--text-muted)">${timeStr}</span></td>
                            <td style="padding: 10px 8px;"><span style="font-size:0.75rem; font-weight:700; color:#10b981;">АКТИВНА</span></td>
                            <td style="padding: 10px 8px; text-align:right">
                                <button class="kick-icon-btn" onclick="kickSession('${esc(s.server)}','${esc(s.infoBaseId)}','${esc(s.sessionId)}')" title="Завершить сеанс">
                                    <span class="material-symbols-sharp" style="font-size:1.1rem">delete</span>
                                </button>
                            </td>
                        </tr>`;
                    }).join('')}
                </tbody>
            </table>`;;
    }

    overlay?.classList.add('active');
    drawer.classList.add('active');
    document.body.classList.add('modal-open');
};

window.closeAnomalyModal = function () {
    const drawer = document.getElementById('anomalyDrawer');
    const overlay = document.getElementById('anomalyDrawerOverlay');
    overlay?.classList.remove('active');
    drawer?.classList.remove('active');
    document.body.classList.remove('modal-open');
};

window.kickUserSessions = async function (server, infoBaseId, userName, dbName) {
    if (!confirm(`Завершить ВСЕ сессии пользователя ${userName} в этой базе?`)) return;

    const sessionsToKick = allData.sessions.filter(s =>
        s.userName === userName &&
        (s.infoBaseId || '').toLowerCase() === (infoBaseId || '').toLowerCase()
    );

    let successCount = 0;
    for (const s of sessionsToKick) {
        try {
            const ok = await connection.invoke("TerminateSession", server, infoBaseId, s.sessionId);
            if (ok) successCount++;
        } catch (e) {
            console.error("Error kicking session:", e);
        }
    }

    showToast(successCount > 0 ? `Завершено ${successCount} сессий` : 'Не удалось завершить сессии', successCount > 0 ? 'success' : 'error');

    // Обновляем содержимое drawer
    setTimeout(() => {
        const drawer = document.getElementById('anomalyDrawer');
        if (drawer && drawer.classList.contains('active') && dbName) {
            showAnomalyModal(dbName);
        }
    }, 1000);
};

// Перехватываем клики по nav-item
document.addEventListener('click', e => {
    const navItem = e.target.closest('.nav-item');
    if (navItem && navItem.dataset.tab) {
        window.switchTab(navItem.dataset.tab);
    }
});

// --- TERMINAL LOGIC ---
let terminal = null;
let savedScripts = [];

window.initTerminal = function() {
    if (!window.userPermissions?.isAdmin) {
        const navItem = document.querySelector('.nav-item[data-tab="terminal"]');
        if (navItem) navItem.style.display = 'none';
        return;
    }

    if (terminal) return;
    
    // Инициализация xterm.js
    terminal = new Terminal({
        cursorBlink: true,
        fontFamily: "'JetBrains Mono', monospace",
        fontSize: 14,
        theme: {
            background: '#000000',
            foreground: '#ffffff',
            cursor: '#00ff00'
        },
        convertEol: true,
        scrollback: 1000
    });
    
    const container = document.getElementById('terminalOutput');
    if (container) {
        terminal.open(container);
        const fitAddon = new FitAddon.FitAddon();
        terminal.loadAddon(fitAddon);
        fitAddon.fit();
        window.addEventListener('resize', () => fitAddon.fit());
        
        terminal.writeln('\x1b[1;32mOneSMonitor Terminal Ready\x1b[0m');
        terminal.writeln('Выполнение команд от имени серверной службы.');
        terminal.writeln('');
    }

    loadTerminalScripts();
};

async function loadTerminalScripts() {
    try {
        const response = await fetch('/api/terminal/scripts');
        if (response.ok) {
            savedScripts = await response.json();
            renderTerminalScripts();
        }
    } catch (e) { console.error("Error loading scripts:", e); }
}

function renderTerminalScripts() {
    const list = document.getElementById('terminalScriptsList');
    if (!list) return;
    
    if (savedScripts.length === 0) {
        list.innerHTML = '<div class="empty-state">Нет сохраненных скриптов</div>';
        return;
    }
    
    list.innerHTML = savedScripts.sort((a,b) => new Date(b.lastUsed) - new Date(a.lastUsed)).map(s => `
        <div class="compact-item" style="cursor:pointer; display:flex; justify-content:space-between; align-items:center; padding:10px 12px; border-radius:8px; margin-bottom:4px" onclick="selectTerminalScript('${esc(s.name)}')">
            <div style="flex:1">
                <div style="font-weight:600; font-size:0.9rem; color:var(--text)">${esc(s.name)}</div>
                <div style="font-size:0.75rem; color:var(--text-muted); margin-top:4px">${esc(s.shell)} • ${new Date(s.lastUsed).toLocaleDateString()}</div>
            </div>
            <div style="display:flex; gap:8px">
                <button class="terminal-btn-icon" style="width:28px; height:28px" onclick="event.stopPropagation(); openScriptModal('${esc(s.name)}')">
                    <span class="material-symbols-sharp" style="font-size:1.1rem">edit_note</span>
                </button>
                <button class="terminal-btn-icon" style="width:28px; height:28px" onclick="event.stopPropagation(); deleteTerminalScript('${esc(s.name)}')">
                    <span class="material-symbols-sharp" style="font-size:1.1rem">delete</span>
                </button>
            </div>
        </div>
    `).join('');
}

window.openScriptModal = function(name = null) {
    const modal = document.getElementById('scriptEditorModal');
    if(name) {
        const script = savedScripts.find(s => s.name === name);
        if(script) {
            document.getElementById('terminalScriptName').value = script.name;
            document.getElementById('terminalCommand').value = script.content;
            document.getElementById('terminalShell').value = script.shell || 'CMD';
        }
    } else {
        document.getElementById('terminalScriptName').value = '';
        document.getElementById('terminalCommand').value = '';
        document.getElementById('terminalShell').value = document.getElementById('terminalShellQuick').value || 'CMD';
    }
    modal.classList.add('active');
};

window.closeScriptModal = function() {
    document.getElementById('scriptEditorModal').classList.remove('active');
};

window.selectTerminalScript = function(name) {
    const script = savedScripts.find(s => s.name === name);
    if (!script) return;
    executeCommandInConsole(script.content, script.shell);
};

window.terminalAction = async function(action) {
    if (action === 'new') {
        openScriptModal();
        return;
    }

    if (action === 'clear') {
        window.terminal?.clear();
        return;
    }

    if (action === 'quick_execute') {
        const input = document.getElementById('quickCommandInput');
        const shell = document.getElementById('terminalShellQuick').value;
        const cmd = input.value.trim();
        if(!cmd) return;
        executeCommandInConsole(cmd, shell);
        input.value = '';
        return;
    }

    if (action === 'save_and_execute') {
        const nameInput = document.getElementById('terminalScriptName');
        const cmdInput = document.getElementById('terminalCommand');
        const shellSelect = document.getElementById('terminalShell');
        
        const name = nameInput.value.trim();
        const content = cmdInput.value.trim();
        const shell = shellSelect.value;
        
        if (!name || !content) { showToast('Заполните имя и текст скрипта', 'error'); return; }
        
        try {
            const response = await fetch('/api/terminal/scripts', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ name, content, shell })
            });
            if (response.ok) {
                showToast('Скрипт сохранен', 'success');
                loadTerminalScripts();
                closeScriptModal();
            }
        } catch (e) { showToast('Ошибка сохранения', 'error'); return; }
    }
};

async function executeCommandInConsole(command, shell) {
    if (!command || !window.terminal) return;
    
    const btn = document.getElementById('terminalExecBtnQuick');
    if(btn) btn.disabled = true;
    
    window.terminal.writeln(`\r\n\x1b[1;34m> [${shell}] Выполнение...\x1b[0m`);
    
    try {
        const response = await fetch('/api/terminal/execute', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ command, shell })
        });
        
        if (response.ok) {
            const result = await response.json();
            window.terminal.write(result.output || 'Команда выполнена (пустой вывод)\r\n');
        } else if (response.status === 403) {
            window.terminal.writeln('\x1b[1;31mОшибка: Доступ запрещен (только для админов)\x1b[0m');
        } else {
            const err = await response.json();
            window.terminal.writeln(`\x1b[1;31mОшибка сервера: ${err.error || response.statusText}\x1b[0m`);
        }
    } catch (e) {
        window.terminal.writeln(`\x1b[1;31mОшибка сети: ${e.message}\x1b[0m`);
    } finally {
        if(btn) btn.disabled = false;
    }
}
// Вызов инициализации терминала при переключении на вкладку
const originalSwitchTab = window.switchTab;
window.switchTab = function(tabId) {
    if (typeof originalSwitchTab === 'function') originalSwitchTab(tabId);
    if (tabId === 'terminal') {
        window.initTerminal();
    }
};


