#!/usr/bin/env python3
"""Download and verify the official Thunderbird release tarball for the GraphSimulator sandbox.

Verification: SHA512SUMS is checked against Mozilla's detached GPG signature (key fetched from
the same release directory into a throwaway keyring), then the tarball against SHA512SUMS.
Installs into <repo>/.sandbox/thunderbird (no system changes, no root).
"""
import hashlib
import os
import shutil
import subprocess
import sys
import tarfile
import urllib.request

VERSION = sys.argv[1] if len(sys.argv) > 1 else "161.0"
BASE = f"https://archive.mozilla.org/pub/thunderbird/releases/{VERSION}"
NAME = f"linux-x86_64/en-US/thunderbird-{VERSION}.tar.xz"
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SANDBOX = os.path.join(ROOT, ".sandbox")
DL = os.path.join(SANDBOX, "downloads")
os.makedirs(DL, exist_ok=True)


def fetch(url, dest):
    if not os.path.exists(dest):
        print(f"GET {url}", flush=True)
        with urllib.request.urlopen(url, timeout=120) as r, open(dest + ".part", "wb") as f:
            shutil.copyfileobj(r, f, 1 << 20)
        os.replace(dest + ".part", dest)
    return dest


sums = fetch(f"{BASE}/SHA512SUMS", os.path.join(DL, f"SHA512SUMS-{VERSION}"))
sig = fetch(f"{BASE}/SHA512SUMS.asc", os.path.join(DL, f"SHA512SUMS-{VERSION}.asc"))
key = fetch(f"{BASE}/KEY", os.path.join(DL, f"KEY-{VERSION}"))

gnupg = os.path.join(DL, "gnupg")
os.makedirs(gnupg, mode=0o700, exist_ok=True)
env = dict(os.environ, GNUPGHOME=gnupg)
subprocess.run(["gpg", "--batch", "--quiet", "--import", key], env=env, check=True)
verify = subprocess.run(["gpg", "--batch", "--status-fd", "1", "--verify", sig, sums], env=env, capture_output=True, text=True)
good = [l for l in verify.stdout.splitlines() if "GOODSIG" in l or "VALIDSIG" in l]
print("\n".join(good) or verify.stdout + verify.stderr)
if verify.returncode != 0 or not good:
    sys.exit("SHA512SUMS signature verification FAILED")

expected = next(l.split()[0] for l in open(sums) if l.rstrip().endswith("  " + NAME))
tarball = fetch(f"{BASE}/{NAME}", os.path.join(DL, os.path.basename(NAME)))
h = hashlib.sha512()
with open(tarball, "rb") as f:
    for chunk in iter(lambda: f.read(1 << 20), b""):
        h.update(chunk)
if h.hexdigest() != expected:
    os.remove(tarball)
    sys.exit(f"SHA512 mismatch for {tarball}")
print(f"sha512 OK {expected[:16]}…")

target = os.path.join(SANDBOX, "thunderbird")
if os.path.exists(target):
    shutil.rmtree(target)
with tarfile.open(tarball) as t:
    t.extractall(SANDBOX, filter="data")
print(f"installed {target}")
print(subprocess.run([os.path.join(target, "thunderbird"), "--version"], capture_output=True, text=True).stdout.strip())
