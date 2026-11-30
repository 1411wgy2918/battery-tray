# -*- coding: utf-8 -*-
"""手柄电量：Windows XInput XInputGetBatteryInformation。

仅当手柄工作在 XInput 模式（X05 Pro 有线/2.4G 的 X-input 档）且固件上报电量时有效；
DInput / Switch / 蓝牙模式或有线供电均返回 None（界面显示灰色空条，不伪造）。
"""
import ctypes
import sys


class BATTERY_INFORMATION(ctypes.Structure):
    _fields_ = [
        ("BatteryType", ctypes.c_ubyte),
        ("_r1", ctypes.c_ubyte * 3),
        ("BatteryLevel", ctypes.c_ubyte),
        ("_r2", ctypes.c_ubyte * 3),
    ]


# BATTERY_TYPE: 0 断开 / 1 未知 / 2 有线 / 3 碱性 / 4 镍镉 / 5 镍氢 / 6 锂电
BATTERY_TYPES = (3, 4, 5, 6)

_dll = None
_tried = False


def _load():
    global _dll, _tried
    if _tried:
        return _dll
    _tried = True
    if sys.platform != "win32":
        return None
    for name in ("xinput1_4.dll", "xinput1_3.dll", "xinput9_1_0.dll"):
        try:
            _dll = getattr(ctypes.windll, name)
            return _dll
        except Exception:
            continue
    return None


def read_battery():
    dll = _load()
    if dll is None:
        return None
    try:
        for slot in range(4):
            info = BATTERY_INFORMATION()
            # 0 = BATTERY_DEVICE_TYPE_GAMEPAD；S_OK=0
            if dll.XInputGetBatteryInformation(slot, 0, ctypes.byref(info)) == 0:
                if info.BatteryType in BATTERY_TYPES and 0 <= info.BatteryLevel <= 4:
                    return int(info.BatteryLevel) * 25
        return None
    except Exception:
        return None
