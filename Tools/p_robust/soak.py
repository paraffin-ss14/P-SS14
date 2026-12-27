"""Run a local Saltern stability test in an isolated data directory."""
import argparse,ctypes
from ctypes import wintypes as wt
from pathlib import Path
import subprocess as sp,threading,os,re,sys,time,json,http.client,queue,datetime

parser=argparse.ArgumentParser()
parser.add_argument('server',type=Path)
parser.add_argument('--out',type=Path,required=True)
parser.add_argument('--minutes',type=int,default=120)
parser.add_argument('--port',type=int,choices=(12148,12149),default=12148)
args=parser.parse_args()
out=args.out.resolve()
test=args.server.resolve()
mode='on'
class Memory(ctypes.Structure):
    _fields_=[('size',wt.DWORD),('faults',wt.DWORD)]+[(s,ctypes.c_size_t) for s in 'peak working a b c e f h private'.split()]
def record():
    m=Memory()
    m.size=ctypes.sizeof(m)
    if not ctypes.windll.psapi.GetProcessMemoryInfo(wt.HANDLE(int(p._handle)),ctypes.byref(m),m.size):
        raise ctypes.WinError()
    return dict(seconds=round(time.monotonic()-start,2),privateMB=round(m.private/1048576,2),workingMB=round(m.working/1048576,2))
from socket import socket, SOCK_DGRAM, SOCK_STREAM, AF_INET
for kind in (SOCK_STREAM, SOCK_DGRAM):
    with socket(AF_INET,kind) as sock:
        sock.bind(('127.0.0.1',args.port))

run='soak-'+datetime.datetime.now().strftime('%Y%m%d-%H%M%S')
d=out/run
(d/'data').mkdir(parents=True)
log=(d/'server.log').open('w',encoding='utf-8')
f=(d/'check.log').open('w',encoding='utf-8')
def report(*s):
    print(*s,flush=True)
    print(*s,file=f,flush=True)
report('Test directory:',str(d))
p=sp.Popen(['dotnet','Robust.Server.dll','--config-file',str(test/'p-robust.local.toml'),'--cvar',f'net.port={args.port}','--cvar',f'status.bind=127.0.0.1:{args.port}','--cvar','net.bindto=127.0.0.1','--cvar','hub.advertise=false','--data-dir',str(d/'data')],cwd=test,env={**os.environ,'P_DECK_RUST':mode},stdin=sp.PIPE,stdout=sp.PIPE,stderr=sp.STDOUT,encoding='utf-8',errors='replace',creationflags=sp.CREATE_NO_WINDOW)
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

client=None
try:
    wait(r'Server Version .* -> Ready',200)
    send('physics3d stats')
    wait('enabled=True maps=',65)
    send('lsmap')
    mid=wait(r'(\d+): .*init: True, paused: False, nent: \d+, grids: \d+',30)[1]

    start=time.monotonic()
    send(f'pdeck bench {mid} 6 3600 repeat')
    wait('Station benchmark ships=6',45)
    samples=[]
    with (d/'metrics.jsonl').open('w',encoding='utf-8') as metrics:
        while True:
            send('physics3d stats')
            result=wait('enabled=True maps=.*',45)[0]
            m=record()
            if "rust=True" not in result:
                raise RuntimeError("Rust unavailable during soak")
            samples.append(m)
            report(m)
            print(json.dumps({**m,'stats':result}),file=metrics,flush=True)
            if m['seconds']>=60*args.minutes: break
            time.sleep(min(30,60*args.minutes-m['seconds']))
finally:
    if p.poll() is None:
        try:
            send('shutdown')
            p.wait(timeout=55)
        except (BrokenPipeError,sp.TimeoutExpired):
            if p.poll() is None:
                p.terminate()
                p.wait(timeout=15)
    t.join(timeout=3)
    report('Server exit:',p.poll())
    log.close()
content=(d/'server.log').read_text(encoding='utf-8')
if p.returncode!=0 or re.search(r'^\[(?:ERRO|FATL|FATAL|ERR |ERROR)',content,re.M):
    raise RuntimeError('See server.log')
results=re.findall(r'Station result ticks=3600 .*',content)
if args.minutes >= 5 and len(results)<max(1,args.minutes//3):
    raise RuntimeError("Station benchmark stopped or severely degraded")
report('Finished',len(samples),'samples',len(results),'windows')
