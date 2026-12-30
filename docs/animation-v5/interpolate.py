"""Offline, alpha-aware motion-compensated sprite in-betweening.
Pillow + NumPy + OpenCV. The desktop pet itself has no Python dependency.
This renders from original same-costume key art, with no blanket crossfade
or repeated frame padding. Occlusion-aware selection avoids double limbs.
"""
from __future__ import annotations
import hashlib,json,os,sys
from pathlib import Path
import numpy as np
from PIL import Image
import cv2
cv2.setNumThreads(1)
W,H=192,208
TRACKS=('idle','think','read','type','wave','approval','fail','pat','rest','play','subagent','celebrate','jump','run-right','run-left')
_X,_Y=np.meshgrid(np.arange(W,dtype=np.float32),np.arange(H,dtype=np.float32))
def _arr(im):
    a=np.asarray(im.convert('RGBA') if isinstance(im,Image.Image) else im,dtype=np.uint8)
    if a.shape!=(H,W,4):raise ValueError(f'Input sprite must be {W}x{H} RGBA, got {a.shape}')
    return a.copy()
def _premul(a):
    f=a.astype(np.float32)/255
    f[:,:,:3]*=f[:,:,3:4]
    return f
def _signature(a):
    p=a.astype(np.uint16)
    p[:,:,:3]=(p[:,:,:3]*p[:,:,3:4]+127)//255
    return hashlib.sha256(p.astype(np.uint8).tobytes()).digest()
def _gray(a):
    """Opacity + luma make both contour and interior linework salient."""
    p=_premul(a)
    v=.2126*p[:,:,0]+.7152*p[:,:,1]+.0722*p[:,:,2]
    return np.clip((.15 + .52*v + .31*p[:,:,3])*255,0,255).astype(np.uint8)
def _flow(a,b):
    dis=cv2.DISOpticalFlow_create(cv2.DISOPTICAL_FLOW_PRESET_MEDIUM)
    dis.setFinestScale(0)
    dis.setVariationalRefinementIterations(15)
    dis.setUseMeanNormalization(True)
    dis.setUseSpatialPropagation(True)
    f=dis.calc(_gray(a),_gray(b),None).astype(np.float32)
    return np.nan_to_num(f,nan=0,posinf=0,neginf=0).clip(-72,72)
def _remap(a,x,y,border=cv2.BORDER_CONSTANT):
    return cv2.remap(a,x.astype(np.float32),y.astype(np.float32),cv2.INTER_LINEAR,
                     borderMode=border,borderValue=0)
def _inverse(flow,t):
    """Inverse of p -> p+t*flow(p), fixed point with damping at folds."""
    x=_X-t*flow[:,:,0];y=_Y-t*flow[:,:,1]
    for _ in range(3):
        q=_remap(flow,x,y,cv2.BORDER_REPLICATE)
        x=.45*x+.55*(_X-t*q[:,:,0]);y=.45*y+.55*(_Y-t*q[:,:,1])
    q=_remap(flow,x,y,cv2.BORDER_REPLICATE)
    res=np.sqrt((x+t*q[:,:,0]-_X)**2+(y+t*q[:,:,1]-_Y)**2)
    return x,y,q,res
def _warp(a,f,g,t):
    x,y,local,res=_inverse(f,t)
    reverse=_remap(g,x+local[:,:,0],y+local[:,:,1],cv2.BORDER_REPLICATE)
    consistency=np.sqrt(np.sum((reverse+local)**2,axis=2))
    conf=np.exp(-np.minimum(consistency,25)**2/49-np.minimum(res,20)**2/16)
    return _remap(a,x,y),conf
def _cleanup(f,base_a,base_b):
    binary=(f[:,:,3]>.12).astype(np.uint8)
    n,labels,stats,_=cv2.connectedComponentsWithStats(binary,8)
    for i in range(1,n):
        if stats[i,cv2.CC_STAT_AREA]<=2:
            region=labels==i
            if not np.any(base_a[:,:,3][region]>.08) and not np.any(base_b[:,:,3][region]>.08):
                f[region]=0
    return f
def _compose(pa,pb,fa,fb,t,a,b):
    aa=pa[:,:,3];ab=pb[:,:,3]
    ca=pa[:,:,:3]/np.maximum(aa[:,:,None],1e-6)
    cb=pb[:,:,:3]/np.maximum(ab[:,:,None],1e-6)
    delta=np.sqrt(np.mean((ca-cb)**2,axis=2))
    both=(aa>.12)&(ab>.12)
    agreement=np.abs(aa-ab)<.17
    good=(fa>.15)&(fb>.15)
    match=agreement & (good | (delta<.065)) & ((~both) | (delta<.16))
    wa=(1-t)*(.3+.7*fa);wb=t*(.3+.7*fb)
    wb=wb/np.maximum(1e-6,wa+wb)
    # Select one coherent body at contested edges, don't union silhouettes.
    if t<.5:
        choose_b=np.zeros_like(aa,dtype=bool)
        choose_b|=(t>.38)&both&agreement&(fb>fa+.55)
    else:
        choose_b=np.ones_like(aa,dtype=bool)
        choose_b&=~((t<.62)&both&agreement&(fa>fb+.55))
    w=np.where(match,wb,choose_b.astype(np.float32))[:,:,None]
    return _cleanup((1-w)*pa+w*pb,a,b)
def _straight(out):
    result=np.empty_like(out)
    aa=np.clip(out[:,:,3],0,1)
    result[:,:,3]=aa
    result[:,:,:3]=np.clip(out[:,:,:3]/np.maximum(aa[:,:,None],1e-6),0,1)
    result[aa<1/255]=0
    return np.rint(np.clip(result,0,1)*255).astype(np.uint8)
class Pair:
    def __init__(self,a,b):
        self.a=a;self.b=b
        self.pa=_premul(a);self.pb=_premul(b)
        self.fa=_flow(a,b);self.fb=_flow(b,a)
        self.high_risk=False
    def at(self,t):
        if t<=0:return self.a.copy()
        if t>=1:return self.b.copy()
        pa,ca=_warp(self.pa,self.fa,self.fb,t)
        pb,cb=_warp(self.pb,self.fb,self.fa,1-t)
        ink=(pa[:,:,3]>.35)|(pb[:,:,3]>.35)
        disagree=(np.abs(pa[:,:,3]-pb[:,:,3])>.4)&ink
        if ink.any() and disagree.sum()/ink.sum()>.22:self.high_risk=True
        return _straight(_compose(pa,pb,ca,cb,t,self.pa,self.pb))
def _allocation(total,n,weights=None):
    if total<n:raise ValueError(f'{total} output intervals cannot preserve {n+1} source anchors')
    if weights is None:weights=np.ones(n)
    w=np.asarray(weights,dtype=float)
    if len(w)!=n or not np.isfinite(w).all() or np.any(w<0):raise ValueError('Bad weights')
    if w.sum()<=0:w=np.ones(n)
    raw=(total-n)*w/w.sum()
    base=np.floor(raw).astype(int)+1
    for i in np.argsort(-(raw-np.floor(raw)))[:total-base.sum()]:base[i]+=1
    return base
def interpolate(keys,count=48,loop=False,weights=None,diagnostics=None):
    """PIL RGBA frames. Each key appears unmodified. A cycle approaches first
    without repeating it. Optional weights per interval, and diagnostic dict."""
    keys=[_arr(k) for k in keys]
    if len(keys)<2:raise ValueError('At least two distinct key drawings required')
    if weights is None:
        keys=[k for i,k in enumerate(keys) if i==0 or _signature(k)!=_signature(keys[i-1])]
        if loop and len(keys)>1 and _signature(keys[-1])==_signature(keys[0]):keys.pop()
    if len(keys)<2:raise ValueError('No actual source motion')
    n=len(keys) if loop else len(keys)-1
    allocation=_allocation(count if loop else count-1,n,weights)
    result=[];risks=[]
    for i,steps in enumerate(allocation):
        a,b=keys[i],keys[(i+1)%len(keys)]
        result.append(a.copy())
        if steps>1:
            pair=Pair(a,b)
            for j in range(1,steps):result.append(pair.at(j/steps))
            if pair.high_risk:risks.append(i)
    if not loop:result.append(keys[-1].copy())
    assert len(result)==count
    if diagnostics is not None:
        diagnostics.update(quality_report(result))
        diagnostics.update({'source_keys':len(keys),'intervals':allocation.tolist(),'high_occlusion_risk_pairs':risks})
    return [Image.fromarray(a,'RGBA') for a in result]
def phases(segments,drop_shared=True):
    result=[]
    for keys,count,loop in segments:
        clip=interpolate(keys,count,loop)
        if drop_shared and result and _signature(_arr(result[-1]))==_signature(_arr(clip[0])):clip=clip[1:]
        result.extend(clip)
    return result
def quality_report(frames):
    a=[_arr(k) for k in frames]
    signatures=[_signature(k) for k in a]
    pm=np.stack([_premul(k) for k in a])
    changed=(np.abs(pm[1:]-pm[:-1]).max(axis=-1)>.035).sum((1,2))
    ink=(pm[:,:,:,3]>.25).sum((1,2))
    return {'count':len(a),'unique_visible':len(set(signatures)),
            'min_significant_changed_pixels':int(changed.min()) if len(changed) else 0,
            'median_significant_changed_pixels':float(np.median(changed)) if len(changed) else 0.,
            'min_visible_pixels':int(ink.min()),'max_visible_pixels':int(ink.max())}
def pack_groups(tracks,skin,out_dir,strict=True):
    """Pack 15 named 48-frame tracks, 3 tracks per 8x18 PNG."""
    out=Path(out_dir);out.mkdir(parents=True,exist_ok=True)
    if not isinstance(tracks,dict):tracks=dict(zip(TRACKS,tracks))
    reports={};files=[]
    for group in range(5):
        canvas=Image.new('RGBA',(W*8,H*18))
        for t,key in enumerate(TRACKS[group*3:group*3+3]):
            fs=tracks[key]
            if len(fs)!=48:raise ValueError(f'{skin}/{key}: need 48 frames')
            report=quality_report(fs)
            if strict and (report['unique_visible']<40 or report['min_visible_pixels']<300):
                raise ValueError(f'{skin}/{key}: deficient visual data {report}')
            reports[key]=report
            for i,sprite in enumerate(fs):
                canvas.paste(Image.fromarray(_arr(sprite),'RGBA'),((i%8)*W,(t*6+i//8)*H))
        path=out/f'firefly-{skin}-motion48-{group}.png'
        canvas.save(path,optimize=True)
        files.append(str(path))
    return files,reports
if __name__=='__main__':
    import argparse
    ap=argparse.ArgumentParser(description=__doc__)
    ap.add_argument('output',type=Path)
    ap.add_argument('keys',nargs='+',type=Path)
    ap.add_argument('--count',type=int,default=48)
    ap.add_argument('--loop',action='store_true')
    cfg=ap.parse_args();diag={}
    frames=interpolate([Image.open(p).convert('RGBA') for p in cfg.keys],cfg.count,cfg.loop,diagnostics=diag)
    cfg.output.mkdir(parents=True,exist_ok=True)
    for i,image in enumerate(frames):image.save(cfg.output/f'{i:03}.png')
    print(json.dumps(diag,indent=2))
