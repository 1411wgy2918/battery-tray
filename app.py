# -*- coding: utf-8 -*-
"""BatteryTray — Windows 托盘电量显示。

右下角托盘图标内画两条电量：上=鼠标（VK M3，HID 0xC2），下=手柄（XInput）。
右键菜单仅四项：设置 / 重启软件 / 退出 / 开机自启动（可勾选）。无其他功能。

运行：  pip install pystray pillow hidapi  →  python app.py
打包：  pyinstaller --onefile --noconsole --name BatteryTray app.py
"""
import os
import subprocess
import sys
import threading
import time

import config
from battery_mouse import read_battery as read_mouse
from battery_pad import read_battery as read_pad

import pystray
from PIL import Image, ImageDraw
import tkinter as tk

# 四色：红(<=25) 橙(<=50) 黄(<=75) 绿(>75)
COLORS = ((220, 38, 38), (245, 158, 11), (234, 179, 8), (22, 163, 74))


def bar_color(pct):
    if pct is None:
        return None
    return COLORS[3] if pct > 75 else COLORS[2] if pct > 50 else COLORS[1] if pct > 25 else COLORS[0]


def make_icon(mp, pp):
    """32x32：上条鼠标，下条手柄；未知只留灰白描边。"""
    img = Image.new("RGBA", (32, 32), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    for y, pct in ((8, mp), (20, pp)):
        d.rounded_rectangle((3, y, 28, y + 6), radius=2,
                            outline=(255, 255, 255, 230), width=1)
        c = bar_color(pct)
        if c is not None:
            w = max(1, int(24 * pct / 100))
            d.rounded_rectangle((4, y + 1, 4 + w, y + 5), radius=1, fill=c + (255,))
    return img


def fmt(v):
    return "未知" if v is None else "%d%%" % v


class App:
    def __init__(self):
        self.cfg = config.load()
        self.mouse_pct = None
        self.pad_pct = None
        self.root = tk.Tk()
        self.root.withdraw()
        menu = pystray.Menu(
            pystray.MenuItem("设置", self.open_settings),
            pystray.MenuItem("重启软件", self.restart),
            pystray.MenuItem("退出", self.quit),
            pystray.MenuItem("开机自启动", self.toggle_autostart,
                             checked=lambda item: config.get_autostart()),
        )
        self.tray = pystray.Icon("BatteryTray", make_icon(None, None),
                                 "鼠标 未知 · 手柄 未知", menu)

    # ---- UI ----
    def refresh(self):
        self.tray.icon = make_icon(self.mouse_pct, self.pad_pct)
        self.tray.title = "鼠标 %s · 手柄 %s" % (fmt(self.mouse_pct), fmt(self.pad_pct))

    def set_values(self, mp=None, pp=None):
        def apply():
            if mp is not None:
                self.mouse_pct = mp
            if pp is not None:
                self.pad_pct = pp
            self.refresh()
        self.root.after(0, apply)

    # ---- menu ----
    def open_settings(self, *_):
        self.root.after(0, self._show_settings)

    def _show_settings(self):
        w = tk.Toplevel(self.root)
        w.title("设置")
        w.resizable(False, False)
        frm = tk.Frame(w, padx=16, pady=14)
        frm.pack()
        tk.Label(frm, text="电量刷新间隔（秒）").grid(row=0, column=0, sticky="w")
        var = tk.IntVar(value=int(self.cfg.get("interval", 60)))
        tk.Spinbox(frm, from_=10, to=3600, increment=10, textvariable=var,
                   width=8, justify="center").grid(row=0, column=1, padx=(10, 0))

        def ok():
            try:
                self.cfg["interval"] = max(10, min(3600, int(var.get())))
            except Exception:
                pass
            config.save(self.cfg)
            w.destroy()

        tk.Button(frm, text="保存", command=ok, width=8).grid(row=1, column=0, columnspan=2, pady=(14, 0))
        w.lift()
        w.focus_force()

    def toggle_autostart(self, icon, item):
        config.set_autostart(not config.get_autostart())
        item.refresh()

    def restart(self, *_):
        try:
            if getattr(sys, "frozen", False):
                subprocess.Popen([sys.executable])
            else:
                script = os.path.abspath(os.path.join(os.path.dirname(__file__), "app.py"))
                subprocess.Popen([sys.executable, script] + sys.argv[1:])
        finally:
            self.quit()

    def quit(self, *_):
        try:
            self.tray.stop()
        except Exception:
            pass
        try:
            self.root.quit()
        except Exception:
            pass
        os._exit(0)

    # ---- readers ----
    def _interval(self):
        return max(10, int(self.cfg.get("interval", 60)))

    def mouse_loop(self):
        while True:
            pct = read_battery_safe(read_mouse, 6.0)
            if pct is not None:
                self.set_values(mp=pct)
            time.sleep(self._interval())

    def pad_loop(self):
        while True:
            pct = read_battery_safe(read_pad)
            if pct is not None:
                self.set_values(pp=pct)
            time.sleep(min(self._interval(), 10))


def read_battery_safe(fn, *a):
    try:
        return fn(*a)
    except Exception:
        return None


def main():
    app = App()
    threading.Thread(target=app.mouse_loop, daemon=True).start()
    threading.Thread(target=app.pad_loop, daemon=True).start()
    app.tray.run_detached()
    app.root.mainloop()


if __name__ == "__main__":
    main()
