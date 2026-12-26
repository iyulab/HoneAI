import pandas as pd, numpy as np, sys
src,out=sys.argv[1:]
q='smooth-or-featured_'
c=[q+'total-votes',q+'smooth',q+'featured-or-disk','wrong_size_warning','petro_theta','petro_th50','petro_th90','elpetro_absmag_r','sersic_nmgy_r','redshift']
d=pd.read_parquet(src,columns=c)
d=d[(d[q+'total-votes']>=30)&(~d.wrong_size_warning.astype(bool))&(d.sersic_nmgy_r>0)]
s=d[q+'smooth'];f=d[q+'featured-or-disk'];d=d[s+f>=20].copy()
d['pf']=d[q+'featured-or-disk']/(d[q+'smooth']+d[q+'featured-or-disk'])
d['mag_r']=22.5-2.5*np.log10(d.sersic_nmgy_r)
rng=np.random.default_rng(20261224); d=d.iloc[rng.permutation(len(d))]
def feats(d,k=1.0):
    x=pd.DataFrame({'petro_theta':d.petro_theta*k,'petro_th50':d.petro_th50*k,'petro_th90':d.petro_th90,'elpetro_absmag_r':d.elpetro_absmag_r,'mag_r':d.mag_r,'redshift':d.redshift})
    x['th90_over_th50']=x.petro_th90/x.petro_th50; return x
x=feats(d); ok=np.isfinite(x).all(axis=1); d=d[ok]; x=x[ok]
print(len(d))
tr=x.iloc[:8000].copy(); tr['answer']=np.where(rng.random(8000)<d.pf.iloc[:8000],'featured','smooth'); tr.to_csv(out+'/train.csv',index=False)
r=x.iloc[8000:]; r.to_csv(out+'/rest.csv',index=False); feats(d.iloc[8000:],1/0.262).to_csv(out+'/rest_f.csv',index=False)
d.iloc[8000:][['pf','mag_r']].to_csv(out+'/truth.csv',index=False)
