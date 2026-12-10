/* ============================================================
   DayZPulse — графический конструктор лаунчера.
   Холст с сеткой, палитра готовых блоков (drag&drop), панель свойств
   и экраны-вкладки. Пишет раскладку, по которой лаунчер рисует окно.
   ============================================================ */
'use strict';

const LauncherDesigner = (() => {
    // Каталог блоков — совпадает с LauncherBlockCatalog в панели/лаунчере.
    const CATALOG = [
        { type: 'header',     title: 'Шапка (устарела)',   icon: '▤',  w: 940, h: 56 },
        { type: 'hero',       title: 'Карточка сервера',   icon: '🎮', w: 940, h: 196 },
        { type: 'serverList', title: 'Список серверов',    icon: '🖧', w: 940, h: 400 },
        { type: 'news',       title: 'Новости',            icon: '📰', w: 940, h: 400 },
        { type: 'shop',       title: 'Магазин',            icon: '🛒', w: 940, h: 480 },
        { type: 'support',    title: 'Поддержка',          icon: '☎',  w: 940, h: 420 },
        { type: 'checks',     title: 'Обновление файлов',  icon: '⭳',  w: 940, h: 420 },
        { type: 'settings',   title: 'Настройки',          icon: '⚙',  w: 940, h: 420 },
        { type: 'serverPanel',title: 'Панель сервера',     icon: '📊', w: 300, h: 120 },
        { type: 'text',       title: 'Текст',              icon: 'T',  w: 300, h: 60 },
        { type: 'image',      title: 'Картинка',           icon: '🖼', w: 300, h: 180 },
        { type: 'button',     title: 'Кнопка',             icon: '🔘', w: 200, h: 44 },
        { type: 'spacer',     title: 'Отступ',             icon: '▭',  w: 940, h: 24 }
    ];

    // Свойства, редактируемые у разных типов блоков.
    const PROPS = {
        news:       [{ key: 'title', label: 'Заголовок', def: 'Новости' }],
        serverPanel:[{ key: 'title', label: 'Заголовок', def: 'Панель сервера' }],
        text:       [{ key: 'text', label: 'Текст', def: '' }, { key: 'size', label: 'Размер шрифта', def: '9.5' }],
        image:      [{ key: 'url', label: 'Адрес картинки', def: '' }],
        button:     [
            { key: 'text', label: 'Текст кнопки', def: 'Кнопка' },
            { key: 'action', label: 'Действие (url / play)', def: 'url' },
            { key: 'value', label: 'Ссылка (для url)', def: '' }
        ],
        header:     [],
        serverList: [{ key: 'title', label: 'Заголовок раздела', def: 'СЕРВЕРЫ СООБЩЕСТВА' }],
        shop:       [{ key: 'title', label: 'Заголовок раздела', def: 'МАГАЗИН СЕРВЕРА' }],
        support:    [{ key: 'title', label: 'Заголовок раздела', def: 'ПОДДЕРЖКА' }],
        checks:     [{ key: 'title', label: 'Заголовок раздела', def: 'ОБНОВЛЕНИЕ ФАЙЛОВ' }],
        settings:   [{ key: 'title', label: 'Заголовок раздела', def: 'НАСТРОЙКИ' }],
        spacer:     []
    };

    let layout = { width: 980, height: 664, screens: [] };
    let activeScreen = null;
    let selected = null;
    let dirty = false;

    // История для undo/redo: снимки JSON раскладки.
    let history = [];
    let historyIndex = -1;
    // Привязка перемещения/размера к сетке (кратно GRID).
    let snapToGrid = true;
    const GRID = 10;

    let canvas, screensBar, palette, props, status;

    const el = (id) => document.getElementById(id);

    /* ------------------------------------------------------------ жизненный цикл */

    async function open() {
        canvas = el('designerCanvas');
        screensBar = el('designerScreens');
        palette = el('designerPalette');
        props = el('designerProps');
        status = el('designerStatus');

        try {
            const data = await api('/launcher/layout');
            layout = normalize(data);
        } catch (error) {
            toast('Не удалось открыть конструктор', error.message, 'error');
            return;
        }

        if (!layout.screens.length) {
            layout = defaultLayout();
        }

        activeScreen = layout.screens[0].id;
        selected = null;
        dirty = false;

        history = [];
        historyIndex = -1;
        pushHistory();

        buildPalette();
        renderScreens();
        renderCanvas();
        renderProps();

        el('designerModal').classList.add('open');
    }

    function close() {
        el('designerModal')?.classList.remove('open');
    }

    /** Приводит раскладку с сервера к рабочему виду (id, массивы, числа). */
    function normalize(data) {
        const out = { width: data?.width || 980, height: data?.height || 664, screens: [] };
        for (const screen of data?.screens ?? []) {
            out.screens.push({
                id: screen.id || ('screen' + out.screens.length),
                title: screen.title || 'Экран',
                icon: screen.icon || '•',
                blocks: (screen.blocks ?? []).map((b) => ({
                    id: b.id || uid(),
                    type: b.type || 'text',
                    x: number(b.x), y: number(b.y),
                    w: number(b.w, 200), h: number(b.h, 80),
                    props: b.props ?? {}
                }))
            });
        }
        return out;
    }

    function number(value, fallback = 0) {
        const n = Number(value);
        return Number.isFinite(n) ? n : fallback;
    }

    function uid() {
        return 'b' + Math.random().toString(36).slice(2, 10);
    }

    /** Встроенная раскладка — как в лаунчере по умолчанию. */
    function defaultLayout() {
        const screens = [
            ['servers', 'Серверы', '🖧', 'serverList'],
            ['update', 'Обновление', '⭳', 'checks'],
            ['shop', 'Магазин', '🛒', 'shop'],
            ['settings', 'Настройки', '⚙', 'settings'],
            ['support', 'Поддержка', '☎', 'support']
        ];

        return {
            width: 980,
            height: 664,
            screens: screens.map(([id, title, icon, blockType]) => ({
                id, title, icon,
                blocks: [
                    { id: uid(), type: 'header', x: 0, y: 0, w: 980, h: 56, props: {} },
                    { id: uid(), type: blockType, x: 20, y: 72, w: 940, h: 572, props: {} }
                ]
            }))
        };
    }

    function currentScreen() {
        return layout.screens.find((s) => s.id === activeScreen) ?? layout.screens[0];
    }

    /* ------------------------------------------------------------ палитра */

    function buildPalette() {
        clearChildren(palette);
        const cap = document.createElement('div');
        cap.className = 'designer-cap';
        cap.textContent = 'Блоки';
        palette.appendChild(cap);

        for (const item of CATALOG) {
            const node = document.createElement('div');
            node.className = 'designer-pal-item';
            node.draggable = true;
            node.dataset.type = item.type;

            const ic = document.createElement('span');
            ic.className = 'designer-pal-ic';
            ic.textContent = item.icon;

            const label = document.createElement('span');
            label.textContent = item.title;

            node.appendChild(ic);
            node.appendChild(label);

            node.addEventListener('dragstart', (event) => {
                event.dataTransfer.setData('text/plain', item.type);
                event.dataTransfer.effectAllowed = 'copy';
            });

            // Клик — добавить в центр холста (альтернатива перетаскиванию).
            node.addEventListener('click', () => addBlock(item.type));

            palette.appendChild(node);
        }
    }

    /* ------------------------------------------------------------ экраны */

    function renderScreens() {
        clearChildren(screensBar);

        for (const screen of layout.screens) {
            const tab = document.createElement('button');
            tab.type = 'button';
            tab.className = 'designer-screen' + (screen.id === activeScreen ? ' active' : '');
            tab.textContent = (screen.icon ? screen.icon + ' ' : '') + screen.title;
            tab.addEventListener('click', () => {
                activeScreen = screen.id;
                selected = null;
                renderScreens();
                renderCanvas();
                renderProps();
            });
            screensBar.appendChild(tab);
        }

        const add = document.createElement('button');
        add.type = 'button';
        add.className = 'designer-screen designer-screen-add';
        add.textContent = '＋ экран';
        add.addEventListener('click', addScreen);
        screensBar.appendChild(add);
    }

    function addScreen() {
        const title = (prompt('Название нового экрана', 'Мой экран') ?? '').trim();
        if (!title) return;

        const id = 'screen' + Date.now().toString(36);
        layout.screens.push({ id, title, icon: '★', blocks: [] });
        activeScreen = id;
        markDirty();
        pushHistory();
        renderScreens();
        renderCanvas();
        renderProps();
    }

    /* ------------------------------------------------------------ холст */

    function renderCanvas() {
        if (!canvas) return;
        canvas.style.width = layout.width + 'px';
        canvas.style.height = layout.height + 'px';
        clearChildren(canvas);

        const screen = currentScreen();
        if (!screen) return;

        for (const block of screen.blocks) {
            canvas.appendChild(buildBlockNode(block));
        }
    }

    function buildBlockNode(block) {
        const node = document.createElement('div');
        node.className = 'designer-block' + (block.id === selected?.id ? ' selected' : '');
        node.dataset.id = block.id;
        node.style.left = block.x + 'px';
        node.style.top = block.y + 'px';
        node.style.width = block.w + 'px';
        node.style.height = block.h + 'px';

        const meta = CATALOG.find((c) => c.type === block.type);
        const label = document.createElement('div');
        label.className = 'designer-block-label';
        label.textContent = (meta?.icon ?? '▭') + '  ' + (meta?.title ?? block.type);
        node.appendChild(label);

        // Ручка изменения размера (справа снизу).
        const handle = document.createElement('div');
        handle.className = 'designer-block-resize';
        node.appendChild(handle);

        // Перетаскивание всего блока.
        node.addEventListener('mousedown', (event) => {
            if (event.target === handle) return;
            startMove(event, block, node);
        });

        // Изменение размера.
        handle.addEventListener('mousedown', (event) => {
            event.stopPropagation();
            startResize(event, block, node);
        });

        node.addEventListener('click', (event) => {
            event.stopPropagation();
            selected = block;
            highlight();
            renderProps();
        });

        return node;
    }

    function highlight() {
        for (const node of canvas.querySelectorAll('.designer-block')) {
            node.classList.toggle('selected', node.dataset.id === selected?.id);
        }
    }

    /** Точка на холсте в координатах раскладки. */
    function toCanvasPoint(event) {
        const rect = canvas.getBoundingClientRect();
        return { x: event.clientX - rect.left, y: event.clientY - rect.top };
    }

    function startMove(event, block, node) {
        event.preventDefault();
        selected = block;
        highlight();
        renderProps();

        const start = toCanvasPoint(event);
        const originX = block.x;
        const originY = block.y;

        const onMove = (e) => {
            const p = toCanvasPoint(e);
            let x = Math.round(originX + (p.x - start.x));
            let y = Math.round(originY + (p.y - start.y));

            if (snapToGrid) {
                x = Math.round(x / GRID) * GRID;
                y = Math.round(y / GRID) * GRID;
            }

            // Не выпускаем за холст.
            x = clamp(x, 0, layout.width - block.w);
            y = clamp(y, 0, layout.height - block.h);

            block.x = x;
            block.y = y;
            node.style.left = x + 'px';
            node.style.top = y + 'px';
        };

        const onUp = () => {
            document.removeEventListener('mousemove', onMove);
            document.removeEventListener('mouseup', onUp);
            markDirty();
            pushHistory();
            renderProps();
        };

        document.addEventListener('mousemove', onMove);
        document.addEventListener('mouseup', onUp);
    }

    function startResize(event, block, node) {
        event.preventDefault();
        selected = block;
        highlight();

        const start = toCanvasPoint(event);
        const originW = block.w;
        const originH = block.h;

        const onMove = (e) => {
            const p = toCanvasPoint(e);
            let w = Math.round(originW + (p.x - start.x));
            let h = Math.round(originH + (p.y - start.y));

            if (snapToGrid) {
                w = Math.round(w / GRID) * GRID;
                h = Math.round(h / GRID) * GRID;
            }

            w = clamp(w, 40, layout.width - block.x);
            h = clamp(h, 24, layout.height - block.y);

            block.w = w;
            block.h = h;
            node.style.width = w + 'px';
            node.style.height = h + 'px';
        };

        const onUp = () => {
            document.removeEventListener('mousemove', onMove);
            document.removeEventListener('mouseup', onUp);
            markDirty();
            pushHistory();
            renderProps();
        };

        document.addEventListener('mousemove', onMove);
        document.addEventListener('mouseup', onUp);
    }

    function clamp(value, min, max) {
        return Math.max(min, Math.min(max, value));
    }

    /* ------------------------------------------------------------ история */

    /** Снимок раскладки в стек истории (для undo/redo). */
    function pushHistory() {
        const snapshot = JSON.stringify(layout);

        // Отбрасываем «будущее», если после undo что-то поменяли.
        history = history.slice(0, historyIndex + 1);

        if (history[history.length - 1] === snapshot) {
            return;
        }

        history.push(snapshot);

        // Ограничиваем глубину истории.
        if (history.length > 60) {
            history.shift();
        }

        historyIndex = history.length - 1;
    }

    function undo() {
        if (historyIndex <= 0) return;
        historyIndex--;
        layout = JSON.parse(history[historyIndex]);
        selected = null;
        markDirty();
        renderScreens();
        renderCanvas();
        renderProps();
    }

    function redo() {
        if (historyIndex >= history.length - 1) return;
        historyIndex++;
        layout = JSON.parse(history[historyIndex]);
        selected = null;
        markDirty();
        renderScreens();
        renderCanvas();
        renderProps();
    }

    /** Дублирует выбранный блок со сдвигом. */
    function duplicateSelected() {
        if (!selected) return;
        const screen = currentScreen();
        if (!screen) return;

        const copy = JSON.parse(JSON.stringify(selected));
        copy.id = uid();
        copy.x = clamp(copy.x + GRID, 0, layout.width - copy.w);
        copy.y = clamp(copy.y + GRID, 0, layout.height - copy.h);

        screen.blocks.push(copy);
        selected = copy;
        markDirty();
        pushHistory();
        renderCanvas();
        renderProps();
    }

    /** Удаляет выбранный блок. */
    function deleteSelected() {
        if (!selected) return;
        const screen = currentScreen();
        if (!screen) return;

        screen.blocks = screen.blocks.filter((b) => b.id !== selected.id);
        selected = null;
        markDirty();
        pushHistory();
        renderCanvas();
        renderProps();
    }

    /** Добавляет блок в центр холста (из палитры кликом). */
    function addBlock(type) {
        const meta = CATALOG.find((c) => c.type === type);
        const screen = currentScreen();
        if (!screen) return;

        const w = meta?.w ?? 300;
        const h = meta?.h ?? 120;
        const block = {
            id: uid(),
            type,
            x: clamp(Math.round((layout.width - w) / 2), 0, layout.width - w),
            y: clamp(Math.round((layout.height - h) / 2), 0, layout.height - h),
            w, h,
            props: {}
        };

        for (const p of PROPS[type] ?? []) {
            block.props[p.key] = p.def ?? '';
        }

        screen.blocks.push(block);
        selected = block;
        markDirty();
        pushHistory();
        renderCanvas();
        renderProps();
    }

    /** Блок, брошенный из палитры на холст. */
    function dropBlock(type, event) {
        const meta = CATALOG.find((c) => c.type === type);
        const screen = currentScreen();
        if (!screen || !meta) return;

        const p = toCanvasPoint(event);
        let bx = clamp(Math.round(p.x - meta.w / 2), 0, Math.max(0, layout.width - meta.w));
        let by = clamp(Math.round(p.y - meta.h / 2), 0, Math.max(0, layout.height - meta.h));

        if (snapToGrid) {
            bx = Math.round(bx / GRID) * GRID;
            by = Math.round(by / GRID) * GRID;
        }

        const block = {
            id: uid(),
            type,
            x: bx,
            y: by,
            w: meta.w, h: meta.h,
            props: {}
        };

        for (const prop of PROPS[type] ?? []) {
            block.props[prop.key] = prop.def ?? '';
        }

        screen.blocks.push(block);
        selected = block;
        markDirty();
        pushHistory();
        renderCanvas();
        renderProps();
    }

    /** Отложенный снимок истории: при быстром наборе не плодим записи. */
    let historyTimer = null;
    function scheduleHistory() {
        clearTimeout(historyTimer);
        historyTimer = setTimeout(pushHistory, 600);
    }

    /* ------------------------------------------------------------ свойства */

    function renderProps() {
        clearChildren(props);

        const cap = document.createElement('div');
        cap.className = 'designer-cap';
        cap.textContent = 'Свойства';
        props.appendChild(cap);

        if (!selected) {
            const hint = document.createElement('div');
            hint.className = 'muted';
            hint.style.padding = '8px';
            hint.style.fontSize = '12px';
            hint.textContent = 'Блок не выбран';
            props.appendChild(hint);
            return;
        }

        const meta = CATALOG.find((c) => c.type === selected.type);

        const head = document.createElement('div');
        head.className = 'designer-prop-head';
        head.textContent = (meta?.icon ?? '▭') + '  ' + (meta?.title ?? selected.type);
        props.appendChild(head);

        // Геометрия.
        for (const field of [['x', 'X'], ['y', 'Y'], ['w', 'Ширина'], ['h', 'Высота']]) {
            props.appendChild(propNumber(field[1], selected[field[0]], (v) => {
                selected[field[0]] = clamp(v, 0, field[0] === 'w' ? layout.width : layout.height);
                markDirty();
                renderCanvas();
                scheduleHistory();
            }));
        }

        // Собственные свойства типа.
        for (const spec of PROPS[selected.type] ?? []) {
            props.appendChild(propText(spec.label, selected.props[spec.key] ?? spec.def ?? '', (v) => {
                selected.props[spec.key] = v;
                markDirty();
                scheduleHistory();
            }));
        }

        const del = document.createElement('button');
        del.type = 'button';
        del.className = 'btn danger sm';
        del.style.marginTop = '10px';
        del.textContent = 'Удалить блок';
        del.addEventListener('click', () => {
            const screen = currentScreen();
            screen.blocks = screen.blocks.filter((b) => b.id !== selected.id);
            selected = null;
            markDirty();
            pushHistory();
            renderCanvas();
            renderProps();
        });
        props.appendChild(del);
    }

    function propText(label, value, onChange) {
        const field = document.createElement('label');
        field.className = 'designer-prop';
        const span = document.createElement('span');
        span.textContent = label;
        const input = document.createElement('input');
        input.type = 'text';
        input.value = value ?? '';
        input.addEventListener('input', () => onChange(input.value));
        field.appendChild(span);
        field.appendChild(input);
        return field;
    }

    function propNumber(label, value, onChange) {
        const field = document.createElement('label');
        field.className = 'designer-prop designer-prop-num';
        const span = document.createElement('span');
        span.textContent = label;
        const input = document.createElement('input');
        input.type = 'number';
        input.value = value ?? 0;
        input.addEventListener('input', () => onChange(Number(input.value) || 0));
        field.appendChild(span);
        field.appendChild(input);
        return field;
    }

    /* ------------------------------------------------------------ сохранение */

    function markDirty() {
        dirty = true;
        if (status) status.textContent = 'есть несохранённые изменения';
    }

    async function save() {
        try {
            await api('/launcher/layout', { method: 'PUT', body: layout });
            dirty = false;
            if (status) status.textContent = 'раскладка сохранена';
            toast('Раскладка сохранена', 'Теперь «Собрать лаунчер» вшивает её в exe.', 'info', 6000);
        } catch (error) {
            toast('Не удалось сохранить', error.message, 'error');
        }
    }

    function reset() {
        askConfirm('Сбросить раскладку к стандартной?', () => {
            layout = defaultLayout();
            activeScreen = layout.screens[0].id;
            selected = null;
            markDirty();
            pushHistory();
            renderScreens();
            renderCanvas();
            renderProps();
        }, 'Сбросить');
    }

    /* ------------------------------------------------------------ предпросмотр */

    /**
     * Живой предпросмотр: рисует окно лаунчера по текущей раскладке — так, как
     * его показал бы сам лаунчер. Каждый блок повторяет своё «зашитое»
     * поведение (список серверов, магазин, новости и т.д.).
     */
    function openPreview() {
        const win = el('previewWindow');
        if (!win) return;

        if (!layout.screens.length) {
            return;
        }

        clearChildren(win);
        win.style.width = layout.width + 'px';
        win.style.height = layout.height + 'px';

        // Панель экранов слева (как в лаунчере) + активный экран справа.
        const sidebar = document.createElement('div');
        sidebar.className = 'pv-side';

        const body = document.createElement('div');
        body.className = 'pv-body';
        body.style.width = layout.width + 'px';
        body.style.height = layout.height + 'px';

        const title = document.createElement('div');
        title.className = 'pv-title';
        title.textContent = 'МЕНЮ';
        sidebar.appendChild(title);

        const screensBox = document.createElement('div');
        screensBox.className = 'pv-screens';
        sidebar.appendChild(screensBox);

        const src = (typeof launcherState !== 'undefined' && launcherState?.settings) ? launcherState.settings : {};
        const servers = (typeof launcherState !== 'undefined' && launcherState?.servers) ? launcherState.servers : [];

        layout.screens.forEach((screen, index) => {
            const item = document.createElement('div');
            item.className = 'pv-screen-item' + (index === 0 ? ' active' : '');
            item.textContent = (screen.icon ? screen.icon + ' ' : '') + screen.title;
            screensBox.appendChild(item);

            item.addEventListener('click', () => {
                screensBox.querySelectorAll('.pv-screen-item').forEach((n) => n.classList.remove('active'));
                item.classList.add('active');
                renderPreviewScreen(body, screen, src, servers);
            });
        });

        win.appendChild(sidebar);
        win.appendChild(body);

        if (layout.screens.length > 0) {
            renderPreviewScreen(body, layout.screens[0], src, servers);
        }

        el('previewHint').textContent =
            `${layout.width}×${layout.height} · экранов: ${layout.screens.length}`;

        el('designerPreviewModal').classList.add('open');
    }

    /** Рисует один экран раскладки в превью. */
    function renderPreviewScreen(body, screen, src, servers) {
        clearChildren(body);

        for (const block of screen.blocks) {
            const node = renderPreviewBlock(block, src, servers);
            if (node) body.appendChild(node);
        }
    }

    /** Рисует один блок в стиле лаунчера (только вид, без действий). */
    function renderPreviewBlock(block, src, servers) {
        const node = document.createElement('div');
        node.className = 'pv-block';
        node.style.left = block.x + 'px';
        node.style.top = block.y + 'px';
        node.style.width = block.w + 'px';
        node.style.height = block.h + 'px';

        const p = block.props ?? {};

        switch (block.type) {
            case 'header':
                node.innerHTML =
                    `<div class="pv-header"><b>${esc(src.title || 'DayZ Pulse')}</b>` +
                    `<span>${esc(src.description || 'лаунчер сообщества')}</span></div>`;
                node.classList.add('pv-header-wrap');
                break;

            case 'serverList': {
                const rows = servers.map((s) =>
                    `<div class="pv-server"><span class="pv-dot" style="background:${esc(s.color || '#3fb950')}"></span>` +
                    `<span class="pv-srv-name">${esc(s.name || s.id)}</span>` +
                    `<span class="pv-srv-map">${esc(s.mapLabel || s.map || '')}</span>` +
                    `<span class="pv-play">ИГРАТЬ</span></div>`).join('');
                node.innerHTML =
                    `<div class="pv-h">${esc(p.title || 'СЕРВЕРЫ СООБЩЕСТВА')}</div>` +
                    (rows || '<div class="pv-empty">Серверов нет</div>');
                break;
            }

            case 'hero': {
                const first = servers[0] ?? {};
                node.innerHTML =
                    `<div class="pv-hero-kicker">● ВЫБРАННЫЙ СЕРВЕР</div>` +
                    `<div class="pv-hero-title">${esc(first.name || 'Название сервера')}</div>` +
                    `<div class="pv-hero-sub">${esc(first.description || 'Описание сервера')}</div>` +
                    `<div class="pv-hero-play">▶ ИГРАТЬ</div>`;
                break;
            }

            case 'news':
                node.innerHTML =
                    `<div class="pv-h">${esc(p.title || 'НОВОСТИ')}</div>` +
                    `<div class="pv-text">${esc(toPlain(src.news || 'Новостей пока нет.'))}</div>`;
                break;

            case 'shop': {
                const items = (src.shopItems ?? []).map((i) =>
                    `<div class="pv-shop-item"><b>${esc(i.name)}</b>` +
                    `<span class="pv-price">${esc(i.price || '')}</span></div>`).join('');
                node.innerHTML =
                    `<div class="pv-h">${esc(p.title || 'МАГАЗИН СЕРВЕРА')}</div>` +
                    (items || '<div class="pv-empty">Товары не заданы</div>');
                break;
            }

            case 'support':
                node.innerHTML =
                    `<div class="pv-h">${esc(p.title || 'ПОДДЕРЖКА')}</div>` +
                    `<div class="pv-text">${esc(src.supportText || 'Связь с администрацией')}</div>` +
                    `<div class="pv-links"><span>Сообщество</span><span>Сайт</span><span>Поддержать</span></div>`;
                break;

            case 'checks':
                node.innerHTML =
                    `<div class="pv-h">${esc(p.title || 'ОБНОВЛЕНИЕ ФАЙЛОВ')}</div>` +
                    `<div class="pv-progress"><i style="width:60%"></i></div>` +
                    `<div class="pv-text">Проверка клиентских файлов сервера</div>`;
                break;

            case 'settings':
                node.innerHTML =
                    `<div class="pv-h">${esc(p.title || 'НАСТРОЙКИ')}</div>` +
                    `<div class="pv-field">Ник в игре</div><div class="pv-input">Survivor</div>`;
                break;

            case 'serverPanel':
                node.innerHTML =
                    `<div class="pv-h">${esc(p.title || 'ПАНЕЛЬ СЕРВЕРА')}</div>` +
                    `<div class="pv-text">онлайн, слоты, пинг</div>`;
                break;

            case 'text':
                node.innerHTML = `<div class="pv-text">${esc(p.text || '')}</div>`;
                node.style.fontSize = (p.size || '9.5') + 'pt';
                break;

            case 'image':
                node.innerHTML = p.url
                    ? `<img src="${esc(p.url)}" alt="">`
                    : `<div class="pv-image-empty">картинка</div>`;
                break;

            case 'button':
                node.innerHTML = `<div class="pv-btn">${esc(p.text || 'Кнопка')}</div>`;
                break;

            case 'spacer':
                node.innerHTML = '';
                break;

            default:
                return null;
        }

        return node;
    }

    /** Простая очистка markdown для превью. */
    function toPlain(text) {
        return String(text)
            .replace(/[#*`_]/g, '')
            .replace(/\[([^\]]+)\]\([^)]+\)/g, '$1')
            .replace(/\s+/g, ' ')
            .trim()
            .slice(0, 300);
    }

    /** Экранирование HTML. */
    function esc(value) {
        return String(value ?? '')
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;');
    }

    /* ------------------------------------------------------------ привязка */

    function bind() {
        el('launcherDesigner')?.addEventListener('click', open);
        el('designerClose')?.addEventListener('click', close);
        el('designerModal')?.addEventListener('click', (event) => {
            if (event.target.id === 'designerModal') close();
        });
        el('designerSave')?.addEventListener('click', save);
        el('designerReset')?.addEventListener('click', reset);
        el('designerUndo')?.addEventListener('click', undo);
        el('designerRedo')?.addEventListener('click', redo);
        el('designerDup')?.addEventListener('click', duplicateSelected);
        el('designerPreview')?.addEventListener('click', openPreview);
        el('previewClose')?.addEventListener('click', () => el('designerPreviewModal')?.classList.remove('open'));
        el('designerPreviewModal')?.addEventListener('click', (event) => {
            if (event.target.id === 'designerPreviewModal') el('designerPreviewModal').classList.remove('open');
        });
        el('designerGrid')?.addEventListener('change', (event) => { snapToGrid = event.target.checked; });

        // Приём блока, брошенного из палитры.
        el('designerCanvas')?.addEventListener('dragover', (event) => {
            event.preventDefault();
            event.dataTransfer.dropEffect = 'copy';
        });
        el('designerCanvas')?.addEventListener('drop', (event) => {
            event.preventDefault();
            const type = event.dataTransfer.getData('text/plain');
            if (type) dropBlock(type, event);
        });

        // Клик по пустому холсту снимает выделение.
        el('designerCanvas')?.addEventListener('click', () => {
            selected = null;
            highlight();
            renderProps();
        });

        // Горячие клавиши: undo/redo, дублирование, удаление (Esc — закрыть).
        document.addEventListener('keydown', (event) => {
            if (!el('designerModal')?.classList.contains('open')) return;

            if (event.ctrlKey && event.key.toLowerCase() === 'z') { event.preventDefault(); undo(); return; }
            if (event.ctrlKey && event.key.toLowerCase() === 'y') { event.preventDefault(); redo(); return; }
            if (event.ctrlKey && event.key.toLowerCase() === 'd') { event.preventDefault(); duplicateSelected(); return; }

            // Delete/Backspace — только когда фокус не в поле ввода.
            const tag = (document.activeElement?.tagName ?? '').toLowerCase();
            if ((event.key === 'Delete' || event.key === 'Backspace') && tag !== 'input' && tag !== 'textarea') {
                event.preventDefault();
                deleteSelected();
            }
        });
    }

    return { bind, open, close, save };
})();
