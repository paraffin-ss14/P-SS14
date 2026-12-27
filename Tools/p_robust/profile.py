"""Summarize measured timings from the local lab or stability run."""
from pathlib import Path
import argparse, json, statistics, re

def fields(line):
    return {k:float(v) for k,v in re.findall(r'([A-Za-z][A-Za-z0-9]*)=(\d+(?:\.\d+)?)',line)}

def summary(path):
    log=(path/'server.log').read_text(encoding='utf-8')
    data={'path':path.name,'errors':len(re.findall(r'^\[(?:ERRO|FATL|FATAL|ERR |ERROR)',log,re.M))}
    peaks=[fields(row) for row in log.splitlines() if row.startswith('tick=')]
    if peaks:
        data['slow_count']=len(peaks)
        data['peak']=max(peaks,key=lambda r:r['elapsedMs'])
        data['slow_phase_counts']={p:sum(max(('preMs','systemsMs','postMs','stateMs'),key=r.get)==p
                                    for r in peaks) for p in ('preMs','systemsMs','postMs','stateMs')}
        data['gc_over_10ms']=sum(p['gcMs']>10 for p in peaks)
        data['state_peaks']=sorted(peaks,key=lambda r:r['stateMs'],reverse=True)[:3]
    data['observer_runs']=[fields(row) for row in log.splitlines() if 'Observer result eyes=' in row]
    windows=[fields(row) for row in log.splitlines() if 'Station result ticks=' in row]
    if windows:
        data['windows']=len(windows)
        data['ticks']=sum(r['ticks'] for r in windows)
        data['maxMs']=max(r['maxMs'] for r in windows)
        data['reaction_count']=sum(r['reactions'] for r in windows)
        for key in ('meanMs','p95Ms','bytesPerTick','entities','activeNPC'):
            vals=[r[key] for r in windows]
            data[key]=dict(first5=round(statistics.mean(vals[:5]),3),last5=round(statistics.mean(vals[-5:]),3),
                min=min(vals),max=max(vals),median=statistics.median(vals))
    metrics=path/'metrics.jsonl'
    if metrics.exists():
        samples=[json.loads(line) for line in metrics.read_text().splitlines()]
        data.update(samples=len(samples),duration=samples[-1]['seconds'])
        for key in ('privateMB','workingMB'):
            vals=[row[key] for row in samples]
            data[key]=dict(first=vals[0],last=vals[-1],peak=max(vals))
            if len(vals)>=45:
                data[key]['minimum_10min_after_warmup']=min(vals[20:40])
                data[key]['minimum_last_10min']=min(vals[-20:])
                data[key]['slope_mib_per_hour_after_warmup']=round(statistics.linear_regression(
                    [s['seconds']/3600 for s in samples[20:]],vals[20:]).slope,2)
    return data

if __name__=='__main__':
    parser=argparse.ArgumentParser()
    parser.add_argument('run',type=Path)
    args=parser.parse_args()
    print(json.dumps(summary(args.run),indent=2))
