#!/usr/bin/env python3
"""Deploys the NetDaemon host with its app plugins, and PVControl's Home Assistant files.

  python deploy/deploy.py apps [--dry-run]           publish, stop the add-on, copy to its folder, start it, verify
  python deploy/deploy.py ha [--write]                  merge src/PVControl/HA into the HA config (dry run without --write)

Machine details come from deploy/local.json (not committed, see local.example.json); the HA URL and token from
src/Host/appsettings.json. Only Python's standard library, plus PyYAML for `ha` (validates the merged files).
"""
import argparse, datetime, fnmatch, io, json, os, re, shutil, subprocess, sys, time, urllib.request

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PUBLISH = os.path.join(ROOT, 'src', 'Host', 'bin', 'Release', 'net11.0', 'publish')
HA_FILES = os.path.join(ROOT, 'src', 'PVControl', 'HA')
# Never overwritten in the add-on folder: the live settings and every app's data.
KEEP = ['appsettings*.json', '*.db', '*.db-shm', '*.db-wal', '*.db-journal', '*.db.bak*', 'held_prices.json', 'totals.json', '*.yaml.bak-*']
# Live app configs kept per plugin before a deploy overwrites them (<App>.yaml.bak-<time>: not *.yaml, NetDaemon
# doesn't read it); the real YAMLs aren't in git, these copies are their history.
YAML_BACKUPS = 10
# PVControl's automations in automations.yaml, by id: replaced, or appended when missing.
AUTOMATIONS = {'1726401911432': 'Mode.yaml', '1792585055022': 'Health.yaml',
               '1793042000001': 'InverterSync.yaml', '1793042000002': 'PriceFetch.yaml',
               '1793042000003': 'ImportLimit.yaml'}
# Retired PVControl automations, removed by id: "charging off" (0 A) and "no export" (export limit) wrote EEPROM; the
# apply script runs both as the integration's mode-8 loops now.
RETIRED = {'1746880755128': 'PV Control - Battery Settings', '1790496917953': 'PV Control - Export Settings'}
SCRIPT = ('pv_control_apply_mode', 'ApplyMode.yaml')              # in scripts.yaml
PACKAGE = ('packages/pv_control_inverter.yaml', 'InverterHelpers.yaml')
# Writes at every quarter boundary (DataLogger rows, the cost log, the quarter tracking): no restart from
# BEFORE_S before a boundary until AFTER_S after it.
BEFORE_S, AFTER_S = 120, 15
# The Supervisor refuses to start an add-on while a backup or restore runs (HTTP 500): 2026-11-10 09:48 a deploy
# stopped NetDaemon during an add-on update's backup and couldn't start it again. Waited for before the stop.
JOB_WAIT_S, JOB_POLL_S = 900, 15
START_RETRY_S, START_POLL_S = 600, 15


def load_config():
    path = os.path.join(ROOT, 'deploy', 'local.json')
    if not os.path.exists(path):
        sys.exit(f'{path} missing: copy deploy/local.example.json and fill it in')
    cfg = json.load(io.open(path, encoding='utf-8'))
    ha = json.load(io.open(os.path.join(ROOT, 'src', 'Host', 'appsettings.json'), encoding='utf-8-sig'))['HomeAssistant']
    cfg['url'] = f"http://{ha['Host']}:{ha.get('Port', 8123)}/api/"
    cfg.setdefault('ssh', f"root@{ha['Host']}")   # the SSH add-on: runs the Supervisor's `ha` CLI
    cfg['token'] = ha['Token']
    return cfg


class Ha:
    def __init__(self, cfg): self.url, self.token = cfg['url'], cfg['token']

    def call(self, path, data=None):
        req = urllib.request.Request(self.url + path, data=None if data is None else json.dumps(data).encode(),
                                     headers={'Authorization': 'Bearer ' + self.token, 'Content-Type': 'application/json'},
                                     method='GET' if data is None else 'POST')
        with urllib.request.urlopen(req, timeout=180) as r:
            return r.read().decode('utf-8', 'replace')

    def state(self, entity):
        try:
            return json.loads(self.call('states/' + entity))
        except Exception:
            return None


def now(): return datetime.datetime.now().strftime('%H:%M:%S')


def seconds_until_allowed(t):
    """0 if a restart may run at t, else the seconds to wait (the quarter-boundary write window)."""
    into = (t.minute % 15) * 60 + t.second
    if into < AFTER_S: return AFTER_S - into
    if into >= 900 - BEFORE_S: return 900 - into + AFTER_S
    return 0


def blocking_jobs(jobs_json):
    """The Supervisor jobs (`ha jobs info --raw-json`) that block an add-on start: a backup or restore not done yet,
    as their names with the reference (the backup's slug)."""
    found = []
    def walk(jobs):
        for j in jobs or []:
            name = j.get('name') or ''
            if not j.get('done') and ('backup' in name or 'restore' in name):
                found.append(f"{name} {j.get('reference') or ''}".strip())
            walk(j.get('child_jobs'))
    walk((json.loads(jobs_json).get('data') or {}).get('jobs'))
    return found


def supervisor_jobs(cfg):
    """The Supervisor's jobs as JSON, via the SSH add-on's `ha` CLI; None if they can't be read."""
    try:
        r = subprocess.run(['ssh', '-o', 'BatchMode=yes', '-o', 'ConnectTimeout=10', cfg['ssh'], 'ha jobs info --raw-json'],
                           capture_output=True, text=True, timeout=30)
        return r.stdout if r.returncode == 0 else None
    except Exception:
        return None


def wait_for_jobs(read, sleep=time.sleep, clock=time.time, wait_s=JOB_WAIT_S, poll_s=JOB_POLL_S):
    """Waits while a backup or restore runs (`read` returns the jobs JSON or None). True when none runs (or the jobs
    can't be read — the start retries then), False if one still runs after `wait_s`."""
    deadline = clock() + wait_s
    while True:
        raw = read()
        if raw is None:
            print(now(), "warning: the Supervisor's jobs can't be read (ssh); not checked for a backup"); return True
        jobs = blocking_jobs(raw)
        if not jobs: return True
        if clock() >= deadline: return False
        print(now(), 'waiting: ' + ', '.join(jobs)); sleep(poll_s)


def retrying(action, sleep=time.sleep, clock=time.time, retry_s=START_RETRY_S, poll_s=START_POLL_S):
    """Runs `action` until it succeeds, for up to `retry_s` (a start refused while a backup began after the check)."""
    deadline = clock() + retry_s
    while True:
        try:
            return action()
        except Exception as e:
            if clock() >= deadline: raise
            print(now(), f'refused ({e}), retrying in {poll_s} s'); sleep(poll_s)


def stale_files(published, deployed):
    """Files of a deployed plugin folder that its new build no longer has (e.g. dependencies the host now provides),
    as paths relative to the folder; never the KEEP files (settings, DBs)."""
    keep = lambda f: any(fnmatch.fnmatch(os.path.basename(f), p) for p in KEEP)
    return sorted(f for f in deployed if f not in set(published) and not keep(f))


def config_problems(plugins_dir, plugins, src=os.path.join(ROOT, 'src')):
    """Why the publish output can't be deployed: a plugin with a sample (src/<App>/<App>.sample.yaml) but no
    <App>.yaml of its own (a fresh clone: deploying would delete the live config with the stale files), or a sample in
    the output (NetDaemon would load it as a second config)."""
    problems = []
    for name in plugins:
        folder = os.path.join(plugins_dir, name)
        if os.path.exists(os.path.join(src, name, name + '.sample.yaml')) and not os.path.exists(os.path.join(folder, name + '.yaml')):
            problems.append(f'{name}: no {name}.yaml (copy src/{name}/{name}.sample.yaml to src/{name}/{name}.yaml and adapt it)')
        problems += [f'{name}: {f} in the output' for f in files_in(folder) if f.endswith('.sample.yaml')]
    return problems


def changed_configs(plugins_dir, live_dir, plugins):
    """Plugins whose <App>.yaml differs from the live one (or is new) — git no longer shows config changes."""
    def read(path): return open(path, 'rb').read() if os.path.exists(path) else None
    return [n for n in plugins if os.path.exists(os.path.join(plugins_dir, n, n + '.yaml'))
            and read(os.path.join(plugins_dir, n, n + '.yaml')) != read(os.path.join(live_dir, n, n + '.yaml'))]


def backup_config(live_dir, name, stamp, keep=YAML_BACKUPS):
    """Copies the live <App>.yaml to <App>.yaml.bak-<stamp> before it's overwritten; keeps the newest `keep`."""
    folder, live = os.path.join(live_dir, name), os.path.join(live_dir, name, name + '.yaml')
    if not os.path.exists(live): return None
    target = live + '.bak-' + stamp
    shutil.copy2(live, target)
    for old in sorted(f for f in os.listdir(folder) if f.startswith(name + '.yaml.bak-'))[:-keep]:
        os.remove(os.path.join(folder, old))
    return target


def install(stop, copy, start):
    """Stops the add-on, copies, starts it again — also if the copy fails, or the stop (then nothing is copied): a stop
    whose answer got lost (a timeout) had stopped it, and nothing started it again. Copying over a running add-on rewrote its
    DLLs under the process: .NET loads a method's code from the mapped file when it first runs, and on 2026-11-07 the
    apps' DisposeAsync at shutdown failed with BadImageFormatException (Bad IL range)."""
    try:
        stop()
    except Exception as e:
        print(now(), f'stop failed ({e}): nothing copied, one start in case it stopped all the same')
        try: start(0)
        except Exception as e2: print(now(), f'start failed too ({e2}): check the add-on')
        raise
    try:
        copy()
    finally:
        start()


def retired_plugins(live_dir, plugins):
    """Plugin folders of the add-on the build no longer has: the host still loads them (every folder there)."""
    if not os.path.isdir(live_dir): return []
    return sorted(d for d in os.listdir(live_dir) if d not in plugins and os.path.isdir(os.path.join(live_dir, d)))


def reload_services(package):
    """What `ha --write` reloads: automations, scripts and every domain of the package (its helpers too: a new or changed
    input_number was only there after the next HA restart)."""
    return [f'{domain}/reload' for domain in ['automation', 'script', *sorted(package)]]


def files_in(folder):
    return [os.path.relpath(os.path.join(d, f), folder).replace(os.sep, '/') for d, _, fs in os.walk(folder) for f in fs]


def git(*args): return subprocess.run(['git', '-C', ROOT] + list(args), capture_output=True, text=True).stdout.strip()


def apps(cfg, dry_run):
    ha = Ha(cfg)
    if git('status', '--porcelain', '--untracked-files=no'):
        print('warning: uncommitted changes, the version will end in .dirty')
    commit = git('rev-parse', '--short', 'HEAD')
    print(now(), 'publish', commit)
    if os.path.isdir(PUBLISH): shutil.rmtree(PUBLISH)
    r = subprocess.run(['dotnet', 'publish', os.path.join(ROOT, 'src', 'Host'), '-c', 'Release'], capture_output=True, text=True)
    if r.returncode: sys.exit(r.stdout[-3000:] + r.stderr[-2000:])
    plugins = sorted(os.listdir(os.path.join(PUBLISH, 'apps', 'plugins')))
    print('plugins:', ', '.join(plugins))
    problems = config_problems(os.path.join(PUBLISH, 'apps', 'plugins'), plugins)
    if problems: sys.exit('not deployed:\n  ' + '\n  '.join(problems))
    live_plugins = os.path.join(cfg['addon_folder'], 'apps', 'plugins')
    changed = changed_configs(os.path.join(PUBLISH, 'apps', 'plugins'), live_plugins, plugins)
    print('config changed:', ', '.join(f'{n}.yaml' for n in changed) if changed else 'none')
    for name in retired_plugins(live_plugins, plugins):   # not deleted: its data may still be wanted
        print(f'warning: {name} is live but not in the build — it keeps running until its folder is removed by hand')
    if dry_run:
        print('dry run: nothing copied, no restart'); return

    while True:   # no backup running, outside the quarter-boundary window — a wait for one can end in the other
        if not wait_for_jobs(lambda: supervisor_jobs(cfg)):
            sys.exit('not deployed: a backup or restore still runs (the add-on could not be started again during it); retry later')
        wait = seconds_until_allowed(datetime.datetime.now())
        if not wait: break
        print(now(), f'waiting {wait} s (quarter-boundary writes)'); time.sleep(wait)

    target = cfg['addon_folder']

    def copy():
        stamp = datetime.datetime.now().strftime('%Y%m%d-%H%M%S')
        for name in changed:
            if (b := backup_config(live_plugins, name, stamp)): print(now(), 'kept the live config as', os.path.basename(b))
        ignore = lambda d, names: [n for n in names if any(fnmatch.fnmatch(n, p) for p in KEEP)]
        shutil.copytree(PUBLISH, target, dirs_exist_ok=True, ignore=ignore)
        print(now(), 'copied to', target)
        for name in plugins:   # a plugin folder holds exactly its build (plus its data): drop what the build no longer has
            new, old = os.path.join(PUBLISH, 'apps', 'plugins', name), os.path.join(target, 'apps', 'plugins', name)
            stale = stale_files(files_in(new), files_in(old))
            for f in stale: os.remove(os.path.join(old, f))
            for d, _, _ in sorted(os.walk(old), key=lambda x: -len(x[0])):
                if d != old and not os.listdir(d): os.rmdir(d)
            if stale: print(f'  {name}: removed {len(stale)} files the build no longer has')

    def stop():
        ha.call('services/hassio/addon_stop', {'addon': cfg['addon']})
        print(now(), 'stopped', cfg['addon'])

    def start(retry_s=START_RETRY_S):
        retrying(lambda: ha.call('services/hassio/addon_start', {'addon': cfg['addon']}), retry_s=retry_s)
        print(now(), 'started', cfg['addon'])

    install(stop, copy, start)

    deadline = time.time() + 180
    sensors = cfg.get('version_entities', [])
    while time.time() < deadline and not all((s := ha.state(e)) and commit in s['state'] for e in sensors):
        time.sleep(5)
    time.sleep(20)   # one cycle
    ok = True
    for e in sensors + cfg.get('check_entities', []):
        s = ha.state(e)
        shown = s['state'] if s else 'missing'
        print(f'  {e}: {shown} {s["attributes"].get("summary", "") if s else ""}')
        if e in sensors and commit not in shown: ok = False
    if not ok: sys.exit(f'{now()} VERSION NOT CONFIRMED: check the add-on log')
    print(now(), 'deployed')


def ha_files(cfg, write):
    import yaml  # PyYAML: only needed here
    conf = cfg['ha_config_folder']
    rd = lambda p: io.open(p, encoding='utf-8').read()
    indent = lambda text, n: ''.join((' ' * n + l if l.strip() else l) for l in text.splitlines(True))
    entry = lambda aid, f: f"- id: '{aid}'\n" + indent(rd(os.path.join(HA_FILES, f)), 2)

    def replace_entry(text, aid, f):
        lines = text.splitlines(True)
        start = next((i for i, l in enumerate(lines) if l.startswith(f"- id: '{aid}'")), None)
        if start is None:
            return text + ('' if text.endswith('\n') else '\n') + entry(aid, f)
        end = next((i for i in range(start + 1, len(lines)) if lines[i].startswith('- ')), len(lines))
        return ''.join(lines[:start]) + entry(aid, f) + ''.join(lines[end:])

    auto_path, script_path, pkg_path = (os.path.join(conf, 'automations.yaml'), os.path.join(conf, 'scripts.yaml'),
                                        os.path.join(conf, *PACKAGE[0].split('/')))
    def remove_entry(text, aid):
        lines = text.splitlines(True)
        start = next((i for i, l in enumerate(lines) if l.startswith(f"- id: '{aid}'")), None)
        if start is None:
            return text
        end = next((i for i in range(start + 1, len(lines)) if lines[i].startswith('- ')), len(lines))
        return ''.join(lines[:start] + lines[end:])

    auto = rd(auto_path); auto2 = auto
    for aid, f in AUTOMATIONS.items():
        auto2 = replace_entry(auto2, aid, f)
    for aid in RETIRED:
        auto2 = remove_entry(auto2, aid)
    scr = rd(script_path); lines = scr.splitlines(True)
    s = next(i for i, l in enumerate(lines) if l.startswith(SCRIPT[0] + ':'))
    e = next((i for i in range(s + 1, len(lines)) if re.match(r'^[A-Za-z0-9_]+:', lines[i])), len(lines))
    scr2 = ''.join(lines[:s]) + SCRIPT[0] + ':\n' + indent(rd(os.path.join(HA_FILES, SCRIPT[1])), 2) + ''.join(lines[e:])
    pkg = rd(pkg_path) if os.path.exists(pkg_path) else ''
    pkg2 = rd(os.path.join(HA_FILES, PACKAGE[1]))

    # Validate: still YAML, no duplicate ids, nothing else lost.
    a, a0 = yaml.safe_load(auto2), yaml.safe_load(auto)
    ids = [x['id'] for x in a]
    assert len(ids) == len(set(ids)), 'duplicate automation id'
    assert len(a) == len(a0) + sum(1 for aid in AUTOMATIONS if f"'{aid}'" not in auto)         - sum(1 for aid in RETIRED if f"'{aid}'" in auto), 'unexpected automation count'
    for x in a0:
        if x['id'] in RETIRED: print('  removed', x['id'], x.get('alias', ''))
    assert set(yaml.safe_load(scr2)) == set(yaml.safe_load(scr)), 'script keys changed'
    yaml.safe_load(pkg2)
    for x in a:
        if x['id'] in AUTOMATIONS: print('  ok', x['id'], x.get('alias', ''))
    changed = [(p, new) for p, old, new in [(auto_path, auto, auto2), (script_path, scr, scr2), (pkg_path, pkg, pkg2)] if old != new]
    print('changed:', ', '.join(os.path.basename(p) for p, _ in changed) or 'nothing')
    if not write or not changed:
        if changed: print('dry run: use --write to apply (backups next to the files)')
        return
    suffix = datetime.datetime.now().strftime('.bak-%Y%m%d-%H%M%S')
    for p, text in changed:
        if os.path.exists(p): shutil.copy2(p, p + suffix)
        io.open(p, 'w', encoding='utf-8', newline='').write(text)
        print('  written', p, '(backup', os.path.basename(p) + suffix + ')')
    ha = Ha(cfg)
    result = json.loads(ha.call('config/core/check_config', {}))
    print('check_config:', result.get('result'), result.get('errors') or '')
    if result.get('result') != 'valid':
        sys.exit('HA config invalid: nothing reloaded; restore the backups')
    services = reload_services(yaml.safe_load(pkg2))
    for svc in services:
        ha.call('services/' + svc, {})
    print(now(), 'called', ', '.join(services))


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = p.add_subparsers(dest='cmd', required=True)
    a = sub.add_parser('apps', help='publish, stop, copy, start, verify')
    a.add_argument('--dry-run', action='store_true', help='publish only')
    h = sub.add_parser('ha', help="merge PVControl's HA files into the HA config")
    h.add_argument('--write', action='store_true', help='apply (otherwise a dry run)')
    args = p.parse_args()
    cfg = load_config()
    apps(cfg, args.dry_run) if args.cmd == 'apps' else ha_files(cfg, args.write)


if __name__ == '__main__':
    main()
