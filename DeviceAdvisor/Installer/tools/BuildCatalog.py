"""Build the embedded table from a WinGet SQLite index, winget-pkgs Git checkout,
and a Chocolatey popularity CSV (Name, Product, Count). Requires PyYAML.
Usage: python BuildCatalog.py INDEX REPOSITORY POPULARITY

Device Advisor: kept from AppDeploy as tooling (not shipped). It reads Catalog.txt from and writes Browse.tsv and
Details.zip to DeviceAdvisor/Installer/Data. After a refresh, update the counts the Installer self-test asserts.
"""
import json
import zipfile
import csv
import re
import sqlite3
import subprocess
import sys
from collections import Counter, defaultdict
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parent.parent / "Data"
RULES = {
    "Web & browsers": "browser chromium firefox browsing web-browser webbrowser browser-extension",
    "Chat & meetings": "chat messaging messenger conference conferencing voip email mail irc communication slack telegram",
    "Office & writing": "office pdf document documents spreadsheet presentation notes markdown writing ebook productivity calendar latex",
    "Audio & video": "audio video music media multimedia recording streaming codec player subtitles transcoder podcast sound",
    "Design & imaging": "image photo photography graphics drawing painting vector illustration cad 3d model slicer screenshot design wallpaper",
    "Files & backup": "file-manager files filemanager backup archive compression sync storage filesystem disk cloud-storage recovery archiver synchronization directory folders file filesystems unrar unzip",
    "Privacy & protection": "antivirus privacy password authentication encryption security credential password-manager cryptography antivirus malware firewall credential certificates encryption security authentication",
    "Network & remote access": "network networking vpn remote-desktop rdp ssh proxy dns remote tcp vnc internet network-monitor tunneling ngrok download downloader wget curl",
    "Programming & build tools": "developer development ide compiler programming sdk git build editor javascript python nodejs debugger coding lint assembler development gitlab sdk dotpeek jetbrains compilation interpreter toolchain libraries test testing visualstudio",
    "Runtimes & frameworks": "runtime framework redistributable jre jdk dotnet java-runtime library",
    "Servers & data": "server database sql kubernetes docker container cloud infrastructure mysql postgres database-management",
    "Science & education": "science scientific education mathematics math physics biology statistics chemistry research astronomy gis",
    "Games & emulation": "game games gaming emulator emulation minecraft steam gameplay retro",
    "Device management": "hardware device driver firmware printer keyboard mouse peripheral rgb bluetooth usb",
    "Windows administration": "administration monitoring system windows-utility management configuration maintenance uninstall registry task-manager customization sysinternals administrator update services diagnostics chocolatey",
    "Terminal & automation": "terminal cli command-line commandline automation shell scripting powershell tui console cygwin bash command prompt jq yaml json",
    "AI & machine learning": "ai llm chatbot gpt chatgpt inference neural ollama generative artificial machine-learning",
    "Business & finance": "finance financial accounting invoice invoicing trading bookkeeping budgeting business payroll tax cryptocurrency bitcoin",
    "Reading & accessibility": "accessibility screen-reader reading braille dictionary translation translate language-learning audiobook dyslexia",
}
FEATURED_MAP = dict(zip(
    ["Web Browsers","Messaging","Media",".NET","Java","Imaging","3D Printing","Documents","Security","File Sharing","Online Storage","Other","Utilities","Compression","VC++ Redistributables","Developer Tools"],
    [list(RULES)[i] for i in [0,1,3,9,9,4,4,2,6,5,5,14,14,5,9,8]]))
OVERRIDES = {
    "OpenAI.ChatGPT":"AI & machine learning","Anthropic.Claude":"AI & machine learning",
    "NVAccess.NVDA":"Reading & accessibility","Microsoft.PowerBI":"Business & finance",
    "Grammarly.Grammarly":"Office & writing","Evernote.Evernote":"Office & writing",
    "WiresharkFoundation.Wireshark":"Network & remote access", "Valve.Steam":"Games & emulation",
    "EpicGames.EpicGamesLauncher":"Games & emulation","Google.EarthPro":"Science & education",
    "Oracle.VirtualBox":"Servers & data","Docker.DockerDesktop":"Servers & data",
    "voidtools.Everything":"Files & backup","CodeSector.TeraCopy":"Files & backup",
    "WinDirStat.WinDirStat":"Files & backup","AntibodySoftware.WizTree":"Files & backup",
}
for pkg in "AnyDesk.AnyDesk TeamViewer.TeamViewer Microsoft.WindowsApp GlavSoft.TightVNC uvncbvba.UltraVNC Tailscale.Tailscale WireGuard.WireGuard ZeroTier.ZeroTierOne Famatech.AdvancedIPScanner".split():
    OVERRIDES[pkg]="Network & remote access"
for pkg in "AgileBits.1Password Bitwarden.Bitwarden DominikReichl.KeePass KeePassXCTeam.KeePassXC".split():
    OVERRIDES[pkg]="Privacy & protection"

def version_key(version):
    return [int(s) if i%2 else s.casefold() for i,s in enumerate(re.split(r"(\d+)",version))]

def normalize(value):
    return re.sub(r"[^a-z0-9]", "", value.casefold())

def silent_manifest(data):
    def supported(inst):
        modes=inst.get("InstallModes",data.get("InstallModes",[]))
        if modes:
            return "silent" in modes
        kind=inst.get("InstallerType",data.get("InstallerType"))
        if kind=="zip":
            kind=inst.get("NestedInstallerType",data.get("NestedInstallerType"))
        switches=dict(data.get("InstallerSwitches") or {})
        switches.update(inst.get("InstallerSwitches") or {})
        return bool(switches.get("Silent")) or kind in {"msi","wix","burn","inno","nullsoft","msix","appx","portable","font"}
    installers=data.get("Installers") or []
    return bool(installers) and all(supported(inst) for inst in installers)

def main(index, repo, popularity):
    db=sqlite3.connect(index)
    known={}
    releases=Counter()
    for rid,pkg,name,version in db.execute("select m.rowid,i.id,n.name,v.version from manifest m join ids i on m.id=i.rowid join names n on m.name=n.rowid join versions v on m.version=v.rowid"):
        releases[pkg]+=1
        if pkg not in known or version_key(version)>version_key(known[pkg][2]):
            known[pkg]=(rid,name,version)
    tags=defaultdict(set)
    for rid,tag in db.execute("select m.manifest,t.tag from tags_map m join tags t on m.tag=t.rowid"):
        tags[rid].add(tag.lower())
    names=defaultdict(set)
    for pkg,(_,name,_) in known.items():
        for alias in [name,pkg,pkg.split(".")[-1]]:
            names[normalize(alias)].add(pkg)
    counts=Counter()
    with open(popularity,encoding="utf-8-sig") as f:
        for row in csv.DictReader(f):
            for key in ["Product","Name"]:
                candidates=names.get(normalize(row[key]),set())
                if len(candidates)==1:
                    pkg=next(iter(candidates))
                    counts[pkg]=max(counts[pkg],int(row["Count"]))
                    break
    featured={}
    for line in (ROOT/"Catalog.txt").read_text(encoding="utf-8").splitlines():
        group,_,pkg=line.split("|")
        featured[pkg]=FEATURED_MAP[group]
    prefix=["git","-C",repo]
    objects={}
    locales={}
    for line in subprocess.check_output(prefix+["ls-tree","-r","HEAD","manifests"]).decode("utf-8").splitlines():
        info,path=line.split("\t",1)
        parts=path.split("/")
        if len(parts)<5: continue
        pkg=".".join(parts[2:-2])
        if pkg in known and parts[-2]==known[pkg][2] and parts[-1].lower().endswith(".locale.en-us.yaml"):
            locales[pkg]=info.split()[2]
        if pkg in known and parts[-2]==known[pkg][2] and parts[-1] in (pkg+".installer.yaml",pkg+".yaml"):
            if pkg not in objects or parts[-1].endswith(".installer.yaml"):
                objects[pkg]=info.split()[2]
    proc=subprocess.Popen(prefix+["cat-file","--batch"],stdin=subprocess.PIPE,stdout=subprocess.PIPE)
    def manifest(oid):
        proc.stdin.write((oid+"\n").encode());proc.stdin.flush()
        size=int(proc.stdout.readline().split()[-1])
        blob=proc.stdout.read(size);proc.stdout.read(1)
        try: return yaml.load(blob,Loader=yaml.CSafeLoader) or {}
        except yaml.YAMLError: return {}
    details=zipfile.ZipFile(ROOT/"Details.zip","w",compression=zipfile.ZIP_DEFLATED)
    rows=[]
    try:
        for pkg,(rid,name,version) in known.items():
            silent=False
            data=manifest(objects[pkg]) if pkg in objects else {}
            if data:
                try: silent=silent_manifest(data)
                except (AttributeError,TypeError,ValueError): pass
            locale=manifest(locales[pkg]) if pkg in locales else {}
            info=locale or data
            variants=[]
            for installer in data.get("Installers",[]) or []:
                merged={**data,**installer}
                codes=[merged.get("ProductCode")]
                for entry in merged.get("AppsAndFeaturesEntries",[]) or []:
                    codes.append(entry.get("ProductCode"))
                variants.append(dict(Arch=merged.get("Architecture",""),Locale=merged.get("InstallerLocale",""),
                    Scope=merged.get("Scope",""),Kind=merged.get("InstallerType",""),
                    Codes=list(dict.fromkeys(str(c) for c in codes if c)),
                    Family=merged.get("PackageFamilyName","")))
            details.writestr(pkg,json.dumps(dict(Publisher=info.get("Publisher",""),Description=info.get("ShortDescription",""),
                Website=info.get("PackageUrl") or info.get("PublisherUrl",""),License=info.get("License",""),
                Version=version,Installers=variants),ensure_ascii=False).encode("utf-8"))
            words=tags[rid] | {str(t).lower() for t in locale.get("Tags",[]) or []}
            title=set(re.findall(r"[a-z]+",(name+" "+pkg).lower()))
            desc=set(re.findall(r"[a-z]+",str(locale.get("ShortDescription","")).lower()))
            scores={}
            for k,v in RULES.items():
                terms=set(v.split())
                scores[k]=4*len(words & terms)+2*len(title & terms)+len(desc & terms)
            best=max(scores,key=scores.get)
            category=OVERRIDES.get(pkg,featured.get(pkg,best if scores[best] else "Other applications"))
            rows.append((category,name,pkg,version,int(silent),counts[pkg],int(pkg in featured),scores.get(category,0),releases[pkg]))
    finally:
        details.close();proc.stdin.close();proc.wait()
    # Use a publisher's established specialty only when at least three categorized
    # products agree and it accounts for at least 85% of its classified packages.
    publishers=defaultdict(Counter)
    for row in rows:
        if row[0]!="Other applications": publishers[row[2].split(".")[0]][row[0]]+=1
    for i,row in enumerate(rows):
        counts_for_vendor=publishers[row[2].split(".")[0]]
        if row[0]=="Other applications" and counts_for_vendor:
            category,n=counts_for_vendor.most_common(1)[0]
            if n>=3 and n>=0.85*sum(counts_for_vendor.values()):
                rows[i]=(category,)+row[1:]
    rows.sort(key=lambda r:(r[0],-r[5],-r[6],-r[7],-r[8],r[1].casefold(),r[2]))
    with (ROOT/"Browse.tsv").open("w",encoding="utf-8",newline="\n") as f:
        for row in rows:
            f.write("\t".join(re.sub(r"[\r\n\t]"," ",str(v)) for v in row[:5])+"\n")
    print(len(rows),"packages;",sum(r[4] for r in rows),"silent;",sum(bool(r[5]) for r in rows),"with download counts")
    print(Counter(r[0] for r in rows))
if __name__=="__main__":
    main(*sys.argv[1:])
