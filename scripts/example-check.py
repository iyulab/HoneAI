#!/usr/bin/env python3
"""Runs the README of examples/first-adoption as a reader would, against a real mloop, and checks where it ends.

  example-check.py --mloop <mloop executable> --feed <folder with the packed HoneAI packages> [--work <empty folder>]

Every bash block is run in order in one shell. Only what a check cannot do as written is replaced: the tool that is installed already, the clone (this tree is
copied), where the packages come from, and the port.
"""
import argparse, json, os, re, shutil, signal, socket, subprocess, sys, tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXAMPLE = os.path.join(ROOT, 'examples', 'first-adoption')


def main():
    a = argparse.ArgumentParser()
    a.add_argument('--mloop', required=True)
    a.add_argument('--feed', required=True)
    a.add_argument('--work')
    o = a.parse_args()
    work = os.path.abspath(o.work or tempfile.mkdtemp(prefix='first-adoption-'))
    with socket.socket() as s:
        s.bind(('127.0.0.1', 0))
        port = str(s.getsockname()[1])
    blocks = re.findall(r'^```bash\n(.*?)^```', open(os.path.join(EXAMPLE, 'README.md'), encoding='utf-8').read(), re.S | re.M)
    if len(blocks) < 4:
        sys.exit(f'found {len(blocks)} bash blocks in the README; the check does not see what it is there to run')
    script = '\n'.join(blocks)

    def swap(old, new):
        nonlocal script
        if old not in script:
            sys.exit(f'the README no longer says: {old}')
        script = script.replace(old, new)

    swap('dotnet tool install --global mloop', 'true')
    swap('git clone --depth 1 https://github.com/iyulab/HoneAI', 'true')
    swap('cp -r HoneAI/examples/first-adoption my-loop', f'mkdir my-loop && (cd "{EXAMPLE}" && tar --exclude bin --exclude obj --exclude app --exclude record -cf - .) | tar -xf - -C my-loop')
    swap('dotnet publish -o app', f'sed -i.bak s/:5000/:{port}/ settings.json && dotnet publish -o app --source "{os.path.abspath(o.feed)}" --source https://api.nuget.org/v3/index.json')
    swap('--port 5000', f'--port {port}')
    swap('export MLOOP_TOKEN', f'for i in $(seq 120); do curl -s localhost:{port}/health > /dev/null && break; sleep 0.5; done\nexport MLOOP_TOKEN')
    # The tool and an unpublished package stay out of the machine's own places.
    env = {**os.environ, 'PATH': os.path.dirname(os.path.abspath(o.mloop)) + os.pathsep + os.environ['PATH'], 'NUGET_PACKAGES': os.path.join(work, 'packages'), 'NO_COLOR': '1'}
    shell = subprocess.Popen(['bash', '-c', 'set -eo pipefail\n' + script + '\napp/loop report --json > ../report.json\napp/loop line a --json > ../line-a.json\n'],
                             cwd=work, env=env, start_new_session=True)
    try:
        code = shell.wait(timeout=900)
    finally:
        try:
            os.killpg(shell.pid, signal.SIGTERM)   # the server it left running
        except ProcessLookupError:
            pass
    if code != 0:
        sys.exit(f'the README stopped with exit code {code}')

    report = json.load(open(os.path.join(work, 'report.json')))
    changes = json.load(open(os.path.join(work, 'line-a.json')))['changes']
    a_now, b_now = report['lines']
    last = report['weeks'][-1]['lines'][0]
    checks = {
        'four weeks are closed': [w['closed'] for w in report['weeks']] == ['2027-01-10', '2027-01-17', '2027-01-24', '2027-01-31'],
        'the model decides on line a': a_now['decides'] == 'model' and a_now['by'] == 'kim',
        'the judge keeps line b': b_now['decides'] == 'judge',
        'the model settled most of line a in the last week': last['byModel'] >= last['decisions'] * 2 / 3,
        'and nothing before the policy that carries the approval': all(l['byModel'] == 0 for w in report['weeks'][:3] for l in w['lines']),
        'the record says how': [c['what'] for c in changes] == ['started', 'put-forward', 'approved'],
    }
    for what, holds in checks.items():
        print(('ok    ' if holds else 'FAILED'), what)
    if not o.work:
        shutil.rmtree(work, ignore_errors=True)
    sys.exit(0 if all(checks.values()) else 1)


if __name__ == '__main__':
    main()
