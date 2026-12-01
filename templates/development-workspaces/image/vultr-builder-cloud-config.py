#!/usr/bin/env python3
"""Emit cloud-config for a disposable Vultr builder from the current image lock."""
import json
from pathlib import Path


HERE = Path(__file__).resolve().parent
lock = json.loads((HERE / "manifest.lock.json").read_text())
serial = lock["os"]["cloudImageSerial"]
if not isinstance(serial, str) or not serial.isascii() or not serial.isdigit():
    raise ValueError("Invalid locked image serial")
source = (HERE / "vultr-builder-boot.py").read_text()
marker = '"__PINNED_SERIAL__"'
if source.count(marker) != 1:
    raise ValueError("Invalid builder boot script")
source = source.replace(marker, json.dumps(serial))
print("#cloud-config")
print(json.dumps({"bootcmd": [["/usr/bin/python3", "-c", source]]}))
