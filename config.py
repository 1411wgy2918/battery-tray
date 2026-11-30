# -*- coding: utf-8 -*-
"""配置与开机自启动（Windows HKCU Run 键）。"""
import json
import os
import sys

APP_NAME = "BatteryTray"
DEFAULTS = {"interval": 60}  # 电量刷新间隔（秒）


def config_dir():
    base = os.environ.get("APPDATA") or os.path.join(os.path.expanduser("~"), ".config")
    d = os.path.join(base, APP_NAME)
    os.makedirs(d, exist_ok=True)
    return d


def config_path():
    return os.path.join(config_dir(), "config.json")


def load():
    try:
        with open(config_path(), encoding="utf-8") as f:
            cfg = json.load(f)
    except Exception:
        cfg = {}
    for k, v in DEFAULTS.items():
        cfg.setdefault(k, v)
    return cfg


def save(cfg):
    try:
        with open(config_path(), "w", encoding="utf-8") as f:
            json.dump(cfg, f, ensure_ascii=False, indent=2)
    except Exception:
        pass


def exe_command():
    """开机自启动写入的命令：打包后为 exe 自身，源码运行为 pythonw + app.py。"""
    if getattr(sys, "frozen", False):
        return '"%s"' % sys.executable
    script = os.path.abspath(os.path.join(os.path.dirname(__file__), "app.py"))
    py = sys.executable
    w = os.path.join(os.path.dirname(py), "pythonw.exe")
    if os.path.exists(w):
        py = w
    return '"%s" "%s"' % (py, script)


def get_autostart():
    if sys.platform != "win32":
        return False
    try:
        import winreg
        k = winreg.OpenKey(winreg.HKEY_CURRENT_USER,
                           r"Software\Microsoft\Windows\CurrentVersion\Run")
        try:
            winreg.QueryValueEx(k, APP_NAME)
            return True
        finally:
            winreg.CloseKey(k)
    except Exception:
        return False


def set_autostart(on):
    if sys.platform != "win32":
        return False
    try:
        import winreg
        k = winreg.OpenKey(winreg.HKEY_CURRENT_USER,
                           r"Software\Microsoft\Windows\CurrentVersion\Run",
                           0, winreg.KEY_SET_VALUE)
        try:
            if on:
                winreg.SetValueEx(k, APP_NAME, 0, winreg.REG_SZ, exe_command())
            else:
                try:
                    winreg.DeleteValue(k, APP_NAME)
                except FileNotFoundError:
                    pass
        finally:
            winreg.CloseKey(k)
        return True
    except Exception:
        return False
