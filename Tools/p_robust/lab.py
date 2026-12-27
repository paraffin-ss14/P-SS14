from pathlib import Path
import subprocess as sp,threading,os,re,sys,time,json,http.client,queue,datetime
import argparse
parser=argparse.ArgumentParser(description='Exercise an isolated Windows SS14 development server on loopback.')
parser.add_argument('--out',type=Path,required=True)
parser.add_argument('--recovery',action='store_true',help='Test a crash of this disposable server and recover the checkpoint.')
parser.add_argument('--server',type=Path,help='Unpacked Windows release for --recovery.')
parser.add_argument('--mode',choices=('on','verify'),default='verify')
args=parser.parse_args()
out=args.out.resolve()
out.mkdir(parents=True,exist_ok=True)
repo=Path(__file__).resolve().parents[2]
test=repo/'bin/Content.Server'
mode=args.mode
from socket import socket, SOCK_DGRAM, SOCK_STREAM, AF_INET
for kind in (SOCK_STREAM, SOCK_DGRAM):
    with socket(AF_INET,kind) as sock:
        sock.bind(('127.0.0.1',12142))
if args.server:
    if not args.recovery:
        parser.error('Only --recovery is supported on release servers.')
    repo=test=args.server.resolve()
    assert (test/'Robust.Server.dll').is_file()
else:
    assert (test/'Content.Server.dll').is_file()
assert (test/'BepuPhysics.dll').is_file()
run=('recovery-' if args.recovery else 'lab-')+mode+'-'+datetime.datetime.now().strftime('%Y%m%d-%H%M%S')
d=out/run
d.mkdir()
(d/'data').mkdir()
log=(d/'server.log').open('w',encoding='utf-8')
f=(d/'check.log').open('w',encoding='utf-8')
def report(*s):
    print(*s,flush=True)
    print(*s,file=f,flush=True)
report('Test directory:',str(d))
def launch():
    launch_args=['dotnet',str(test/('Robust.Server.dll' if args.server else 'Content.Server.dll')),
                 '--config-file',str(repo/'p-robust.local.toml'),
                 '--cvar','net.bindto=127.0.0.1','--cvar','status.bind=127.0.0.1:12142',
                 '--cvar','net.port=12142','--cvar','hub.advertise=false',
                 '--cvar','admin.admins_count_in_playercount=true',
                 '--cvar','server_performance.slow_tick_logging=true',
                 '--cvar','server_performance.slow_tick_threshold_ms=60','--data-dir',str(d/'data')]
    if not args.server:
        launch_args.extend(['--mount-dir',str(repo/'RobustToolbox/Resources'),'--mount-dir',str(repo/'Resources')])
    return sp.Popen(launch_args,cwd=repo,env={**os.environ,'P_DECK_RUST':mode,'P_DECK_LAB':'1','P_DECK_PARALLEL_GAS':'1'},
                    stdin=sp.PIPE,stdout=sp.PIPE,stderr=sp.STDOUT,encoding='utf-8',errors='replace',
                    creationflags=sp.CREATE_NO_WINDOW)
p=launch()
q=queue.Queue()
def read():
    for line in p.stdout:
        line=re.sub(r'\x1b\[[\d;]*[a-zA-Z]','',line.rstrip())
        log.write(line+'\n')
        log.flush()
        q.put(line)
    q.put(None)
t=threading.Thread(target=read,daemon=True)
t.start()
def wait(pattern,limit=15):
    end=time.monotonic()+limit
    while time.monotonic()<end:
        try: s=q.get(timeout=.5)
        except queue.Empty: continue
        if s is None: raise RuntimeError('Server exited. See server.log')
        m=re.search(pattern,s,re.I)
        if m:
            report(s)
            return m
    raise TimeoutError(pattern)
def send(text):
    report('>',text)
    p.stdin.write(text+'\n')
    p.stdin.flush()
def status():
    req=http.client.HTTPConnection('127.0.0.1',12142,timeout=8)
    req.request('GET','/status')
    resp=req.getresponse()
    assert resp.status==200,resp.status
    data=json.loads(resp.read())
    (d/'status.json').write_text(json.dumps(data,ensure_ascii=False,indent=2),encoding='utf-8')
    report('HTTP',resp.status, {k:v for k,v in data.items() if k in ('name','map','preset','players','round_id','run_level')})
    req.close()
    assert 'P-RobustToolbox' in data.get('name')
    assert data['map']=='Saltern' and data['run_level']==1 and data['preset']=='Sandbox',data
    return data
try:
    wait(r'Server Version .* -> Ready',200)
    send('physics3d stats')
    wait('enabled=True maps=',65)
    send('lsmap')
    mid=wait(r'(\d+): .*init: True, paused: False, nent: \d+, grids: \d+',30)[1]
    send('lsgrid')
    grid=wait(r'map: '+mid+r', ent: (\d+)')[1]
    data=status()
    sockets=sp.check_output(['netstat','-ano'],text=True,errors='ignore')
    sockets=[l.strip() for l in sockets.splitlines() if re.search(r'^\s*(TCP|UDP)\s+\S+:12142\s',l)]
    report('\n'.join(sockets))
    assert sockets and all('127.0.0.1:12142' in l for l in sockets)
    assert any('UDP' in l for l in sockets) and any('LISTEN' in l for l in sockets)
    def cmd(c,rx,timeout=12):
        send('pdeck '+c)
        return wait(rx,timeout)
    def stats():
        return cmd('stats '+root,r'levels=(\d+) tiles=(\d+) mass=(\S+) rebuilds=(\d+) openings=(\d+) falls=(\d+) landed=(\d+) drop=(\S+) gasMoles=(\S+) lifts=(\d+) cabinKPa=(\S+)')
    demo=cmd('demo '+mid+' 2400 2400',r'base=(\d+) upper=(\d+) up=(\d+) down=(\d+) lift=(\d+) back=(\d+) hatch=(\d+) build=(\d+)',25)
    root,upper,up,down,lift,back,hatch,build=demo.groups()
    time.sleep(2.5)
    if args.recovery:
        endpoints=cmd('utilitydemo '+root,r'Utilities cable=(\d+) (\d+) pipe=(\d+) (\d+)')
        time.sleep(.8)
        cmd('risers '+root,'Connected power=1 pipes=1 ducts=1')
        cmd('autosave '+mid+' 300',r'Autosave map=',40)
        wait(r'Checkpoint saved ships=1',140)
        ck=d/'data/multideck/checkpoints'
        assert len(list(ck.glob('*.zip')))==1
        (ck/'partial.tmp').write_bytes(b'test')
        (ck/('9'*19+'-'+'A'*64+'.zip')).write_bytes(b'bad')
        p.kill()
        p.wait(timeout=20)
        t.join(timeout=3)
        log.close()
        report('Stopped isolated test instance',p.returncode)
        log=(d/'recovered.log').open('w',encoding='utf-8')
        p=launch()
        q=queue.Queue()
        t=threading.Thread(target=read,daemon=True)
        t.start()
        wait(r'Server Version .* -> Ready',200)
        send('physics3d stats')
        wait('enabled=True maps=',65)
        restored=cmd('recover',r'Recovered map=(\d+) grids=(\d+) ships=1 base=(\d+)',160)
        root=restored[3]
        time.sleep(3)
        cmd('risers '+root,'Connected power=1 pipes=1 ducts=1')
        stats()
        send('lsmap')
        wait('^'+restored[1]+': .*init: True, paused: False',40)
    for hard in ('',' hard'):
        impact=cmd('impact '+mid+(' 4500 4500' if not hard else ' 4200 4200')+hard,r'Impact test left=(\d+) right=(\d+)',45)
        time.sleep(1.7)
        for side in impact.groups():
            cmd('stats '+side,r'levels=.*contacts=[1-9]\d* .*breaches='+('1' if hard else '0'))
    if not args.recovery:
        endpoints=cmd('utilitydemo '+root,r'Utilities cable=(\d+) (\d+) pipe=(\d+) (\d+)')
        time.sleep(1)
        cmd('risers '+root,'Connected power=1 pipes=1 ducts=1')
        for a,b in [(1,2),(3,4)]:
            cmd(f'unlink {endpoints[a]} {endpoints[b]}','Riser removed')
        time.sleep(.8)
        cmd('risers '+root,'Connected power=0 pipes=0 ducts=1')
        for travel in ('stairs','lift'):
            npc=cmd(f'courier {root} {travel}',r'Navigating npc=(\d+)')[1]
            wait(f'Navigation npc={npc} arrived=True',70)
        cmd('firetest '+root,'Test fire started=True')
        time.sleep(.8)
        cmd('risers '+root,r'ignitions=[1-9]')
        cmd('bench '+mid+' 6 1200','Station benchmark',45)
        for count in (100,200,300):
            cmd(f'observe {grid} {count} 180','Started observers=',35)
            result=wait(r'Observer result eyes=(\d+) .*states=(\d+) bytes=(\d+)',120)
            assert int(result[1])==count and int(result[2])==240*count and int(result[3])>0
        send('physics3d stats')
        wait(r'enabled=True .*rust=True .*gasWindows=[1-9]\d* reused=[1-9]\d* gasRegions=[1-9]')
        cmd('peaks 128','End slow ticks',25)
finally:
    if p.poll() is None:
        try:
            send('shutdown')
            p.wait(timeout=45)
        except (BrokenPipeError,sp.TimeoutExpired):
            if p.poll() is None:
                p.terminate()
                p.wait(timeout=20)
    t.join(timeout=3)
    report('Server exit:',p.poll())
assert p.returncode==0

for path in d.glob('*.log'):
    assert not re.search(r'^\[(?:ERRO|FATL|FATAL|ERR |ERROR)',path.read_text(encoding='utf-8'),re.M),path
report('PASS')
