#!/usr/bin/env bash
# ------------------------------------------------------------
#  Установка панели DayZPulse на Linux (Debian/Ubuntu, Fedora, Arch).
#
#  Что делает:
#    1) распаковывает архив панели в /opt/dayzpulse;
#    2) создаёт systemd-юнит dayzpulse.service;
#    3) включает автозапуск и запускает службу.
#
#  Использование:
#    sudo ./install-linux.sh [архив.tar.gz]
#
#  По умолчанию берёт dayzpulse-linux-x64.tar.gz рядом со скриптом.
#  Каталог данных по умолчанию — /var/lib/dayzpulse (переопределяется
#  переменной DAYZPULSE_HOME).
# ------------------------------------------------------------
set -euo pipefail

APP_DIR="/opt/dayzpulse"
DATA_DIR="${DAYZPULSE_HOME:-/var/lib/dayzpulse}"
UNIT_PATH="/etc/systemd/system/dayzpulse.service"

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
ARCHIVE="${1:-$SCRIPT_DIR/dayzpulse-linux-x64.tar.gz}"

if [ "$(id -u)" -ne 0 ]; then
    echo "Нужны права root: sudo $0 $*" >&2
    exit 1
fi

if [ ! -f "$ARCHIVE" ]; then
    echo "Не найден архив: $ARCHIVE" >&2
    echo "Положите рядом dayzpulse-linux-x64.tar.gz или укажите путь аргументом." >&2
    exit 1
fi

if ! command -v systemctl >/dev/null 2>&1; then
    echo "systemctl не найден — нужен systemd (Debian/Ubuntu, Fedora, Arch)." >&2
    exit 1
fi

# .NET-рантайм умеет работать только с OpenSSL 1.1/3.x. На самых свежих
# дистрибутивах (например Fedora 45) система несёт OpenSSL 4.0, и панель
# падает с «No usable version of libssl was found». Ставим совместимый пакет
# openssl3-libs, если он доступен и нужен.
ensure_openssl() {
    if [ -e /usr/lib64/libssl.so.3 ] || [ -e /usr/lib/x86_64-linux-gnu/libssl.so.3 ] || \
       [ -e /usr/lib/libssl.so.3 ]; then
        return 0
    fi

    echo "==> Нужна библиотека OpenSSL 3 (её требует .NET)"
    if command -v dnf >/dev/null 2>&1; then
        dnf -y install openssl3-libs >/dev/null 2>&1 || \
            dnf -y install compat-openssl11 >/dev/null 2>&1 || true
    elif command -v apt-get >/dev/null 2>&1; then
        apt-get -y install libssl3 >/dev/null 2>&1 || \
            apt-get -y install libssl1.1 >/dev/null 2>&1 || true
    elif command -v pacman >/dev/null 2>&1; then
        pacman -Sy --noconfirm openssl >/dev/null 2>&1 || true
    fi

    if [ ! -e /usr/lib64/libssl.so.3 ] && [ ! -e /usr/lib/x86_64-linux-gnu/libssl.so.3 ]; then
        echo "ВНИМАНИЕ: не удалось автоматически поставить libssl.so.3." >&2
        echo "  На Fedora: sudo dnf install openssl3-libs" >&2
        echo "  На Debian/Ubuntu: sudo apt install libssl3" >&2
        echo "  Без неё панель не запустится (.NET требует OpenSSL 1.1/3.x)." >&2
    fi
}

# SteamCMD — 32-битное приложение. Без 32-битного glibc он не запускается
# («cannot execute: required file not found»), а значит сервер DayZ и моды
# не установятся. Ставим 32-битные библиотеки заранее.
ensure_32bit() {
    if [ -e /lib/ld-linux.so.2 ] || [ -e /lib32/ld-linux.so.2 ]; then
        return 0
    fi

    echo "==> Нужны 32-битные библиотеки (их требует SteamCMD)"
    if command -v dnf >/dev/null 2>&1; then
        dnf -y install glibc.i686 libstdc++.i686 >/dev/null 2>&1 || true
    elif command -v apt-get >/dev/null 2>&1; then
        dpkg --add-architecture i386 >/dev/null 2>&1 || true
        apt-get -y update >/dev/null 2>&1 || true
        apt-get -y install libc6:i386 libstdc++6:i386 >/dev/null 2>&1 || true
    elif command -v pacman >/dev/null 2>&1; then
        pacman -Sy --noconfirm lib32-glibc lib32-libstdc++ >/dev/null 2>&1 || true
    fi
}

ensure_openssl
ensure_32bit

echo "==> Остановка прежней службы (если есть)"
systemctl stop dayzpulse 2>/dev/null || true

echo "==> Распаковка в $APP_DIR"
rm -rf "$APP_DIR"
mkdir -p "$APP_DIR"

# Распаковка во временный каталог и перенос: tar от root из /tmp сохраняет
# SELinux-контекст user_tmp_t, и systemd отказывается запускать файл
# (203/EXEC, Permission denied). Кладём штатно и восстанавливаем контекст.
tar -xzf "$ARCHIVE" -C "$APP_DIR"

# Гарантируем права на запуск основного файла.
chmod 755 "$APP_DIR/DayZPulse" 2>/dev/null || true
chmod -R a+rX "$APP_DIR" 2>/dev/null || true

# SELinux: сбрасываем контекст к штатному для /opt (usr_t).
if command -v restorecon >/dev/null 2>&1; then
    restorecon -R "$APP_DIR" >/dev/null 2>&1 || true
fi

echo "==> Каталог данных $DATA_DIR"
mkdir -p "$DATA_DIR"

# Панель работает службой от root: так она может запускать серверы DayZ,
# менять их конфиги, ставить моды через SteamCMD и сама перезапускаться при
# самообновлении. Это аналог LocalSystem в Windows-версии.
echo "==> Запись systemd-юнита"
cat > "$UNIT_PATH" <<EOF
[Unit]
Description=DayZ Pulse - панель управления игровым сервером
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
ExecStart=$APP_DIR/DayZPulse --service --no-browser --data-dir=$DATA_DIR
WorkingDirectory=$DATA_DIR
Environment=DAYZPULSE_HOME=$DATA_DIR
Environment=DOTNET_CLI_TELEMETRY_OPTOUT=1
Restart=always
RestartSec=5
KillSignal=SIGINT
TimeoutStopSec=20
# Серверы DayZ работают отдельными юнитами и не должны гибнуть с панелью.
KillMode=process

[Install]
WantedBy=multi-user.target
EOF

echo "==> Запуск службы"
systemctl daemon-reload
systemctl enable dayzpulse >/dev/null 2>&1 || true
systemctl restart dayzpulse

# Ярлык для запуска панели. На Linux панель — headless-служба, трея у неё нет,
# поэтому создаём .desktop: запись в системном меню приложений (видна всем) и,
# если установка шла через sudo, — ярлык на рабочем столе пользователя.
# Exec зовёт саму панель командой open: порт читается из настроек, поэтому
# смена порта не ломает ярлык.
echo "==> Ярлык для запуска панели"
ICON_SRC="$APP_DIR/wwwroot/assets/logo.png"
ICON_DST="$APP_DIR/logo.png"
if [ -f "$ICON_SRC" ]; then
    cp -f "$ICON_SRC" "$ICON_DST" 2>/dev/null || true
fi

DESKTOP_CONTENT="[Desktop Entry]
Type=Application
Name=DayZ Pulse
Comment=Панель управления игровым сервером
Exec=$APP_DIR/DayZPulse open --data-dir=$DATA_DIR
Icon=$ICON_DST
Terminal=false
Categories=Network;Game;"

# Системное меню приложений.
mkdir -p /usr/share/applications
printf '%s\n' "$DESKTOP_CONTENT" > /usr/share/applications/dayzpulse.desktop

# Ярлык на рабочем столе пользователя, который запускал sudo.
REAL_USER="${SUDO_USER:-}"
if [ -n "$REAL_USER" ] && [ "$REAL_USER" != "root" ]; then
    USER_HOME="$(getent passwd "$REAL_USER" | cut -d: -f6)"
    if [ -n "$USER_HOME" ] && [ -d "$USER_HOME" ]; then
        for dir in "$USER_HOME/Рабочий стол" "$USER_HOME/Desktop" "$USER_HOME/桌面"; do
            if [ -d "$dir" ]; then
                cp -f /usr/share/applications/dayzpulse.desktop "$dir/dayzpulse.desktop"
                chmod +x "$dir/dayzpulse.desktop" 2>/dev/null || true
                chown "$REAL_USER" "$dir/dayzpulse.desktop" 2>/dev/null || true
                echo "    Ярлык: $dir/dayzpulse.desktop"
            fi
        done
        mkdir -p "$USER_HOME/.local/share/applications"
        cp -f /usr/share/applications/dayzpulse.desktop "$USER_HOME/.local/share/applications/dayzpulse.desktop"
        chown -R "$REAL_USER" "$USER_HOME/.local/share/applications/dayzpulse.desktop" 2>/dev/null || true
    fi
fi

sleep 2
if systemctl is-active --quiet dayzpulse; then
    PORT="$(grep -o '"port"[^,]*' "$DATA_DIR/data/settings.json" 2>/dev/null | grep -o '[0-9]\+' | head -1 || true)"
    PORT="${PORT:-8730}"
    echo ""
    echo "Готово. Панель запущена."
    echo "  Адрес:      http://127.0.0.1:$PORT/"
    echo "  Служба:     systemctl status dayzpulse"
    echo "  Журнал:     journalctl -u dayzpulse -f"
    echo "  Данные:     $DATA_DIR"
else
    echo "Служба не поднялась. Смотрите журнал: journalctl -u dayzpulse -n 50 --no-pager" >&2
    exit 1
fi
