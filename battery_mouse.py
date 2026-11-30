# -*- coding: utf-8 -*-
"""VK M3 / M3 Lite 鼠标电量：打开厂方 HID 集合，等待 0xC2 通知。

协议来源 docs/技术文档.md（逆向自原厂 MFC，mist-m3 验证）：
- VID 0x248A（USB，PID 5C2E/5D2E/5E2E）或 0x249A（2.4G，PID 5C2F）
- 优先使用厂商集合 usage_page 0xFF01（系统鼠标集合 Windows 不允许打开）
- 33 字节报文；0xC2 通知：[1] 高半字节=当前档 低半字节=档数，[2]=电量%，[3]=充电标志
- 设备约每小时主动上报一次；读不到返回 None，绝不伪造
"""
import time

VIDS = (0x248A, 0x249A)


def _pick(devs):
    best = None
    for d in devs:
        if d["vendor_id"] not in VIDS:
            continue
        if d.get("usage_page") == 0xFF01:
            return d
        if d.get("usage_page") == 1 and d.get("usage") == 0 and best is None:
            best = d
    return best


def read_battery(timeout_s=6.0):
    """打开鼠标 → 发 0x10 查询 → 等待 0xC2，返回 int 电量或 None。"""
    try:
        import hid
    except ImportError:
        return None
    dev = None
    try:
        d = _pick(hid.enumerate())
        if not d:
            return None
        dev = hid.device()
        dev.open_path(d["path"])
        # 0x10 设备信息查询（33 字节，首字节为 report ID 0）
        pkt = bytearray(33)
        pkt[1] = 0x10
        pkt[32] = sum(pkt[5:32]) & 0xFF
        try:
            dev.write(pkt)
        except Exception:
            pass
        end = time.time() + timeout_s
        while time.time() < end:
            try:
                buf = bytes(dev.read(64, timeout_ms=200) or b"")
            except Exception:
                break
            if not buf:
                continue
            b = buf[1:] if (buf[0] == 0x00 and len(buf) > 1) else buf
            if b[0] == 0xC2 and len(b) >= 3:
                pct = b[2]
                if 0 < pct <= 100:
                    return pct
        return None
    except Exception:
        return None
    finally:
        if dev:
            try:
                dev.close()
            except Exception:
                pass
