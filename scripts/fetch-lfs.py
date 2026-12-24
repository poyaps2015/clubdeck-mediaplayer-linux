#!/usr/bin/env python3
"""Replace Git LFS pointer files under a directory with the real objects.

Some builders check out the repository without Git LFS. Each pointer names its
object by SHA-256 and size, so every download is verified against the committed
pointer. Files that are already real are left alone.
"""
import hashlib
import json
import os
import re
import shutil
import sys
import tempfile
import time
import urllib.request
from concurrent.futures import ThreadPoolExecutor

POINTER = re.compile(
    rb"version https://git-lfs\.github\.com/spec/v1\noid sha256:([0-9a-f]{64})\nsize (\d+)\n"
)


def find_pointers(root):
    pointers = {}
    for folder, _, names in os.walk(root):
        for name in names:
            path = os.path.join(folder, name)
            if os.path.getsize(path) > 1024:
                continue
            with open(path, "rb") as handle:
                match = POINTER.fullmatch(handle.read())
            if match:
                key = (match[1].decode(), int(match[2]))
                pointers.setdefault(key, []).append(path)
    return pointers


def retry(action):
    for attempt in range(1, 4):
        try:
            return action()
        except Exception:
            if attempt == 3:
                raise
            time.sleep(attempt * 5)


def batch(url, keys):
    body = {
        "operation": "download",
        "transfers": ["basic"],
        "objects": [{"oid": oid, "size": size} for oid, size in keys],
    }
    request = urllib.request.Request(
        url + "/objects/batch",
        data=json.dumps(body).encode(),
        headers={
            "Accept": "application/vnd.git-lfs+json",
            "Content-Type": "application/vnd.git-lfs+json",
        },
    )

    def send():
        with urllib.request.urlopen(request, timeout=60) as response:
            return json.load(response)["objects"]

    return retry(send)


def fetch(entry, pointers):
    oid = entry["oid"]
    if "actions" not in entry:
        raise RuntimeError(f"LFS object {oid} is unavailable: {entry.get('error')}")
    action = entry["actions"]["download"]
    request = urllib.request.Request(action["href"], headers=action.get("header", {}))

    def download():
        digest = hashlib.sha256()
        size = 0
        with tempfile.NamedTemporaryFile(delete=False) as target:
            try:
                with urllib.request.urlopen(request, timeout=300) as response:
                    while chunk := response.read(1024 * 1024):
                        digest.update(chunk)
                        size += len(chunk)
                        target.write(chunk)
                if digest.hexdigest() != oid or (oid, size) not in pointers:
                    raise RuntimeError(f"LFS object {oid} failed verification")
            except BaseException:
                os.unlink(target.name)
                raise
        return target.name, size

    downloaded, size = retry(download)
    for path in pointers[(oid, size)]:
        # copyfile overwrites the contents and keeps the file's mode.
        shutil.copyfile(downloaded, path)
    os.unlink(downloaded)


def main(root, url):
    pointers = find_pointers(root)
    keys = sorted(pointers)
    print(f"{len(keys)} LFS objects to fetch", flush=True)
    with ThreadPoolExecutor(max_workers=8) as pool:
        for start in range(0, len(keys), 100):
            entries = batch(url, keys[start : start + 100])
            list(pool.map(lambda entry: fetch(entry, pointers), entries))
    if find_pointers(root):
        sys.exit("Git LFS pointers remain after fetching")


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2].rstrip("/"))
