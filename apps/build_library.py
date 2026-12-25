#!/usr/bin/env python3
"""Fills Carstick's app library from APK files kept on this computer. Not needed to use Carstick:
it downloads the apps of catalog.json by itself.

catalog.json (next to this script) lists the apps. Each of an app's files names where it
comes from ("url", or "from": a file, or a member of a zip, relative to the sources folder) and the
SHA-256 it must have. This script copies each one to apps/files/..., checks it, and makes
a small icon from the APK. Carstick.exe then installs from apps/files and checks the same
SHA-256 again before every install.

The APKs and icons are not in git (see .gitignore): several of them may not be
redistributed. Only the catalogue and this script are.

catalog.local.json (optional, next to catalog.json, never in the public copy) has the same form and
holds your own entries: they are added to the library, and one with the id of an entry
of catalog.json takes its place. Carstick reads it the same way. --pin writes each
entry's pins back into the file it came from.

  build_library.py            fill apps/files and apps/icons, checking every file
  build_library.py --pin      after adding or updating an entry: write each file's size and
                              SHA-256 into catalog.json from the source as it is now (and
                              the package and version code, when aapt2 is found). Review
                              the diff: the pins are what "this exact file" means.
  build_library.py --check    compare catalog.json with what the APKs say about themselves

An entry can name other entries that come with it: "requires" (installed before it, it does
not work without them) and "bundles" (installed right after it). Carstick installs them with
it, each only when the car lacks that version or a newer one, and leaves them on the car when
the app is uninstalled. Every run checks those references (see check_parts).

Needs Python 3.8+. Icons need Pillow and aapt2 (Android SDK build-tools); without them the
library is still built, and Carstick draws a letter instead.
"""
import argparse
import glob
import hashlib
import io
import json
import os
import re
import shutil
import subprocess
import sys
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
CATALOG = os.path.join(HERE, "catalog.json")
LOCAL = os.path.join(HERE, "catalog.local.json")   # your own entries, never in the public copy


def load_catalogs():
    """[(path, catalogue)]: catalog.json, then catalog.local.json when it exists."""
    out = []
    for path in (CATALOG, LOCAL):
        if path == CATALOG or os.path.exists(path):
            with open(path, encoding="utf-8") as f:
                cat = json.load(f)
            if not isinstance(cat.get("apps"), list):
                raise SystemExit("%s has no \"apps\" list." % os.path.basename(path))
            out.append((path, cat))
    return out


def merged_apps(catalogs):
    """The library's entries: the local ones replace an entry of the same id, the others are added."""
    apps = list(catalogs[0][1]["apps"])
    for _, cat in catalogs[1:]:
        for a in cat["apps"]:
            at = next((i for i, b in enumerate(apps) if b.get("id") == a.get("id")), None)
            if at is None:
                apps.append(a)
            else:
                apps[at] = a
    return apps


def check_parts(apps):
    """Problems with the "requires" and "bundles" lists, as [(id, text)]: the same rules as
    Carstick's AppLibrary.ResolveParts, which leaves such an entry out of the store. A part is
    an entry Carstick installs (not "manual"), with a package of its own, named once, and with
    no parts itself (one level)."""
    by_id = {}
    for a in apps:
        by_id.setdefault(a.get("id"), a)
    problems = []
    for a in apps:
        seen = set()
        for key in ("requires", "bundles"):
            if key not in a or a[key] is None:
                continue
            ids = a[key]
            if not isinstance(ids, list) or not all(isinstance(i, str) and i for i in ids):
                problems.append((a.get("id"), "\"%s\" must be a list of ids" % key))
                continue
            for i in ids:
                p = by_id.get(i)
                why = ("\"%s\" is not in the library" % i if p is None
                       else "it names itself" if p is a
                       else "\"%s\" is named twice" % i if i in seen
                       else "\"%s\" is not installed by Carstick (install: manual)" % i if p.get("install") == "manual"
                       else "\"%s\" has no package or no files" % i if not p.get("package") or not p.get("files")
                       else "\"%s\" is the same app (%s)" % (i, p.get("package")) if p.get("package") == a.get("package")
                       else "\"%s\" has parts of its own" % i if p.get("requires") or p.get("bundles")
                       else None)
                seen.add(i)
                if why:
                    problems.append((a.get("id"), "%s: %s" % (key, why)))
    return problems


def parts_line(app):
    """ "requires a, b; bundles c" for the --check listing, or ""."""
    out = []
    for key in ("requires", "bundles"):
        if app.get(key):
            out.append("%s %s" % (key, ", ".join(app[key])))
    return "; ".join(out)


def json_indent(path):
    """The indent the file is written with (2 when it cannot be told), so that --pin keeps it."""
    try:
        with open(path, encoding="utf-8") as f:
            for line in f:
                m = re.match(r"^( +)\S", line)
                if m:
                    return len(m.group(1))
    except OSError:
        pass
    return 2


def sha256_of(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def safe_rel(path):
    """A path inside the library: relative, forward slashes, no way out."""
    p = path.replace("\\", "/")
    if p.startswith("/") or ":" in p or ".." in p.split("/"):
        raise ValueError("not a path inside the library: " + path)
    return p


def open_source(src, root):
    """A readable binary stream for a file's "from" entry."""
    if "file" in src:
        return open(os.path.join(root, src["file"]), "rb")
    z = zipfile.ZipFile(os.path.join(root, src["archive"]))
    return z.open(src["member"])


def describe(src):
    return src["file"] if "file" in src else src["archive"] + " : " + src["member"]


def copy_checked(src, root, dest, want_sha, want_size):
    """Copies to dest through a temp file; the copy only gets its name when it is the pinned file."""
    os.makedirs(os.path.dirname(dest), exist_ok=True)
    tmp = dest + ".part"
    h = hashlib.sha256()
    size = 0
    with open_source(src, root) as r, open(tmp, "wb") as w:
        for block in iter(lambda: r.read(1 << 20), b""):
            h.update(block)
            size += len(block)
            w.write(block)
    if (want_sha and h.hexdigest() != want_sha.lower()) or (want_size and size != want_size):
        os.remove(tmp)
        raise ValueError("%s is not the pinned file (size %d, sha256 %s)" % (describe(src), size, h.hexdigest()))
    os.replace(tmp, dest)


def find_aapt2():
    roots = [os.environ.get("ANDROID_HOME"), os.environ.get("ANDROID_SDK_ROOT"),
             os.path.join(os.environ.get("LOCALAPPDATA", ""), "Android", "Sdk")]
    found = []
    for r in roots:
        if r:
            found += glob.glob(os.path.join(r, "build-tools", "*", "aapt2*"))
    found = [f for f in found if os.path.basename(f).lower() in ("aapt2", "aapt2.exe")]
    if found:
        def version(p):
            return [int(x) for x in re.findall(r"\d+", os.path.basename(os.path.dirname(p)))]
        return sorted(found, key=version)[-1]
    return shutil.which("aapt2")


def badging(aapt2, apk):
    out = subprocess.run([aapt2, "dump", "badging", apk], capture_output=True, text=True,
                         encoding="utf-8", errors="replace").stdout
    info = {"icons": {}}
    m = re.search(r"^package: name='([^']*)' versionCode='(\d*)' versionName='([^']*)'(.*)$", out, re.M)
    if m:
        info["package"], info["versionCode"], info["versionName"] = m.group(1), int(m.group(2) or 0), m.group(3)
        info["split"] = " split='" in m.group(4)
    for d, p in re.findall(r"^application-icon-(\d+):'([^']*)'", out, re.M):
        info["icons"][int(d)] = p
    m = re.search(r"^application-label:'([^']*)'", out, re.M)
    info["label"] = m.group(1) if m else ""
    return info


def make_icon(aapt2, apk, out):
    """A 96 px PNG of the app's launcher icon. Returns a reason when there is none."""
    try:
        from PIL import Image
    except ImportError:
        return "Pillow is not installed"
    if not aapt2:
        return "aapt2 was not found"
    icons = badging(aapt2, apk)["icons"]
    with zipfile.ZipFile(apk) as z:
        names = z.namelist()
        bitmap = (".png", ".webp", ".jpg")
        data = None
        for _, p in sorted(icons.items(), reverse=True):
            if p in names and p.lower().endswith(bitmap):
                data = z.read(p)
                break
        if data is None and icons:
            # An adaptive icon (XML): the bitmaps of the same resource in the density folders,
            # if the APK still ships them for old launchers (resource names shortened by the
            # build, as in res/BW.xml, are found through the resource table).
            xml = next(iter(icons.values()))
            dump = subprocess.run([aapt2, "dump", "resources", apk], capture_output=True, text=True,
                                  encoding="utf-8", errors="replace").stdout
            for block in re.split(r"\n(?=\s*resource 0x)", dump):
                files = re.findall(r"\(file\) (\S+) type=", block)
                if xml in files:
                    same = [n for n in files if n.lower().endswith(bitmap) and n in names]
                    if same:
                        data = z.read(max(same, key=lambda n: z.getinfo(n).file_size))
                    break
        if data is None and icons:
            # Else the same name as a bitmap in a density folder.
            base = os.path.splitext(os.path.basename(next(iter(icons.values()))))[0]
            want = {base, base + "_round", "ic_launcher", "ic_launcher_round"}
            cands = [n for n in names if n.lower().endswith(bitmap) and re.match(r"res/(mipmap|drawable)[^/]*/", n)
                     and os.path.splitext(os.path.basename(n))[0] in want]
            if cands:
                data = z.read(max(cands, key=lambda n: z.getinfo(n).file_size))
        if data is None:
            return "no bitmap launcher icon in the APK"
    img = Image.open(io.BytesIO(data)).convert("RGBA").resize((96, 96), Image.LANCZOS)
    os.makedirs(os.path.dirname(out), exist_ok=True)
    img.save(out, "PNG")
    return None


def add_sources(catalogs):
    """catalog.local.json can say where this computer keeps files that catalog.json only has an address for:
    "sources": {"files/...": {"file": ...} or {"archive": ..., "member": ...}}. Returns the entries' own files
    without any source: Carstick downloads those itself."""
    where = {}
    for _, cat in catalogs[1:]:
        where.update(cat.get("sources") or {})
    return lambda fl: fl.get("from") or where.get(fl["path"])


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--sources", default=os.path.normpath(os.path.join(HERE, "..", "..")),
                    help="folder the catalogue's \"from\" paths are relative to (default: the folder above Carstick)")
    ap.add_argument("--pin", action="store_true", help="write sizes and SHA-256 into catalog.json from the sources")
    ap.add_argument("--check", action="store_true", help="compare catalog.json with the APKs in apps/files")
    ap.add_argument("--no-icons", action="store_true")
    args = ap.parse_args()

    catalogs = load_catalogs()
    source_of = add_sources(catalogs)
    aapt2 = find_aapt2()
    problems = 0

    if args.pin:
        for app in (a for _, cat in catalogs for a in cat["apps"]):
            for fl in app.get("files", []):
                if not source_of(fl):
                    continue
                h = hashlib.sha256()
                size = 0
                with open_source(source_of(fl), args.sources) as r:
                    for block in iter(lambda: r.read(1 << 20), b""):
                        h.update(block)
                        size += len(block)
                if fl.get("sha256") != h.hexdigest() or fl.get("size") != size:
                    print("pinned  %-12s %s  (%d bytes)" % (app["id"], h.hexdigest(), size))
                fl["sha256"], fl["size"] = h.hexdigest(), size
        written = []
        for path, cat in catalogs:
            # Only a file whose pins changed is written, in its own indent: an untouched
            # catalog.local.json stays byte for byte as it was.
            with open(path, encoding="utf-8") as f:
                if json.load(f) == cat:
                    continue
            indent = json_indent(path)
            with open(path, "w", encoding="utf-8", newline="\n") as f:
                json.dump(cat, f, indent=indent, ensure_ascii=False)
                f.write("\n")
            written.append(os.path.basename(path))
        for app_id, why in check_parts(merged_apps(catalogs)):
            print("PARTS   %-12s %s" % (app_id, why))
        print((" and ".join(written) + " written." if written else "No pin changed, nothing written.") +
              " Now run this script without --pin, then with --check.")
        return 0

    if len(catalogs) > 1:
        print("with     catalog.local.json (%d entries)" % len(catalogs[1][1]["apps"]))
    merged = merged_apps(catalogs)
    for app_id, why in check_parts(merged):
        problems += 1
        print("FAILED  %-12s %s (Carstick leaves this entry out of the store)" % (app_id, why))
    for app in merged:
        if args.check and parts_line(app):
            print("parts   %-12s %s" % (app["id"], parts_line(app)))
        base_apk = None
        for fl in app.get("files", []):
            dest = os.path.join(HERE, safe_rel(fl["path"]).replace("/", os.sep))
            if not source_of(fl) and not os.path.exists(dest):
                print("online  %-12s %s (Carstick downloads it when it is installed)" % (app["id"], fl["path"]))
                continue
            try:
                if not fl.get("sha256"):
                    raise ValueError("no sha256 in the catalogue: run with --pin, and review")
                if args.check:
                    if not os.path.exists(dest):
                        raise ValueError("not in the library: run without --check first")
                elif os.path.exists(dest) and os.path.getsize(dest) == fl.get("size") and sha256_of(dest) == fl["sha256"].lower():
                    print("ok      %-12s %s" % (app["id"], fl["path"]))
                else:
                    copy_checked(source_of(fl), args.sources, dest, fl["sha256"], fl.get("size"))
                    print("copied  %-12s %s" % (app["id"], fl["path"]))
                if aapt2:
                    info = badging(aapt2, dest)
                    if not info.get("split", False):
                        base_apk = dest
                        said = (info.get("package"), info.get("versionCode"))
                        if said != (app.get("package"), app.get("versionCode")):
                            raise ValueError("the APK says %s, version code %s (%s); the catalogue says %s, %s" % (
                                said[0], said[1], info.get("versionName"), app.get("package"), app.get("versionCode")))
                        if args.check:
                            print("matches %-12s %s %s (code %s), \"%s\"" % (app["id"], said[0], info.get("versionName"), said[1], info.get("label")))
                    elif info.get("package") != app.get("package"):
                        raise ValueError("a split of %s, not of %s" % (info.get("package"), app.get("package")))
            except (OSError, KeyError, ValueError, zipfile.BadZipFile) as e:
                problems += 1
                print("FAILED  %-12s %s: %s" % (app["id"], fl.get("path"), e))
        if app.get("icon") and base_apk and not args.no_icons and not args.check:
            icon = os.path.join(HERE, safe_rel(app["icon"]).replace("/", os.sep))
            if not os.path.exists(icon):
                why = make_icon(aapt2, base_apk, icon)
                print(("icon    %-12s %s" % (app["id"], app["icon"])) if why is None else ("no icon %-12s %s" % (app["id"], why)))

    if not aapt2:
        print("aapt2 was not found: packages and version codes were not compared, no icons were made.")
    print("%d problem(s)." % problems if problems else "All good.")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
