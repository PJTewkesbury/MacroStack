#!/usr/bin/env bash
set -euo pipefail

# Phase 1: Raspberry Pi Zero 2W preparation for MacroStack (Raspberry Pi OS Lite 64-bit / arm64)
if [[ $EUID -ne 0 ]]; then
  echo "Please run as root: sudo bash scripts/setup-pi-zero-2w.sh"
  exit 1
fi

echo "=== [1/5] Updating apt & installing libgphoto2 / gphoto2 / USB tools ==="
apt-get update
apt-get install -y --no-install-recommends \
  gphoto2 \
  libgphoto2-6 \
  libgphoto2-dev \
  usbutils \
  libicu-dev

echo "=== [2/5] Disabling GVFS camera auto-mounters (prevents USB device claim conflicts) ==="
systemctl --global mask gvfs-gphoto2-volume-monitor.service 2>/dev/null || true
chmod -x /usr/lib/gvfs/gvfs-gphoto2-volume-monitor 2>/dev/null || true
chmod -x /usr/lib/gvfs/gvfsd-gphoto2 2>/dev/null || true

echo "=== [3/5] Installing Canon USB udev rule ==="
cat <<'EOF' >/etc/udev/rules.d/99-canon-macrostack.rules
# Allow non-root users in plugdev group to access Canon EOS cameras (7D Mk II, 5D Mk IV, etc.)
SUBSYSTEM=="usb", ATTR{idVendor}=="04a9", MODE="0666", GROUP="plugdev"
EOF
udevadm control --reload-rules
udevadm trigger

echo "=== [4/5] Tuning GPU memory split for headless 512 MB Pi Zero 2W ==="
BOOT_CFG="/boot/firmware/config.txt"
if [[ ! -f "$BOOT_CFG" ]]; then
  BOOT_CFG="/boot/config.txt"
fi
if [[ -f "$BOOT_CFG" ]]; then
  if grep -q '^gpu_mem=' "$BOOT_CFG"; then
    sed -i 's/^gpu_mem=.*/gpu_mem=16/' "$BOOT_CFG"
  else
    echo "" >>"$BOOT_CFG"
    echo "# MacroStack: minimize GPU memory on 512 MB Pi Zero 2W" >>"$BOOT_CFG"
    echo "gpu_mem=16" >>"$BOOT_CFG"
  fi
fi

echo "=== [5/5] Ensuring 2 GB swapfile safety net ==="
if [[ -f /etc/dphys-swapfile ]]; then
  sed -i 's/^CONF_SWAPSIZE=.*/CONF_SWAPSIZE=2048/' /etc/dphys-swapfile
  dphys-swapfile setup
  dphys-swapfile swapon || systemctl restart dphys-swapfile
elif ! swapon --show | grep -q '/swapfile'; then
  fallocate -l 2G /swapfile
  chmod 600 /swapfile
  mkswap /swapfile
  swapon /swapfile
  if ! grep -q '/swapfile' /etc/fstab; then
    echo '/swapfile none swap sw 0 0' >>/etc/fstab
  fi
fi
sysctl -w vm.swappiness=20 >/dev/null
echo 'vm.swappiness=20' >/etc/sysctl.d/99-macrostack.conf

echo ""
echo "Setup complete! Recommended next steps:"
echo "  1. Reboot so gpu_mem=16 takes effect: sudo reboot"
echo "  2. Connect Canon 7D Mk II or 5D Mk IV via USB OTG (lens switch on AF!)"
echo "  3. Verify detection: gphoto2 --auto-detect"
echo "  4. Run MacroStack.Cli with: DOTNET_GCHeapHardLimit=0x11000000 ./MacroStack.Cli detect"
