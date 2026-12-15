import re,glob,sys
REMOVE = '--remove' in sys.argv
skip=set('Update LateUpdate OnGUI Awake Start OnDestroy OnEnable OnDisable OnEnabled OnDisabled OnSettingsUI OnLevelLoaded OnLevelUnloading OnCreated OnReleased Compare Equals GetHashCode ToString Main'.split())
kw=set('if for while switch foreach catch using lock return new typeof sizeof checked unchecked fixed'.split())
def blank_comments_strings(s):
    out=list(s); i=0; n=len(s)
    while i<n:
        if s.startswith('//',i):
            j=s.find('\n',i); j=n if j<0 else j
            for k in range(i,j): out[k]=' '
            i=j
        elif s.startswith('/*',i):
            j=s.find('*/',i)+2
            for k in range(i,j):
                if s[k]!='\n': out[k]=' '
            i=j
        elif s[i]=='"' or (s[i]=='@' and i+1<n and s[i+1]=='"'):
            verb = s[i]=='@'; j=i+(2 if verb else 1)
            while j<n:
                if not verb and s[j]=='\\': j+=2; continue
                if s[j]=='"':
                    if verb and j+1<n and s[j+1]=='"': j+=2; continue
                    break
                j+=1
            # keep string content (method names passed as strings count as uses), blank only quotes
            i=j+1
        elif s[i]=="'":
            j=i+1
            while j<n and s[j]!="'":
                j+= 2 if s[j]=='\\' else 1
            for k in range(i,j+1): out[k]=' '
            i=j+1
        else: i+=1
    return ''.join(out)
decl=re.compile(r'^[ \t]*(?:(?:public|private|internal|protected|static|override|virtual|sealed|readonly|unsafe|extern|new)\s+)*[\w<>\[\],\.]+\s+(\w+)\s*\([^;{]*\)\s*(?:where[^{]*)?\{', re.M)
files=sorted(glob.glob('*.cs'))
src={f:open(f,encoding='utf-8').read() for f in files}
cl={f:blank_comments_strings(s) for f,s in src.items()}
meths=[]  # (file,name,start,end)
for f,c in cl.items():
    for m in decl.finditer(c):
        name=m.group(1)
        if name in kw: continue
        i=m.end()-1; depth=0; j=i
        while j<len(c):
            if c[j]=='{': depth+=1
            elif c[j]=='}':
                depth-=1
                if depth==0: break
            j+=1
        meths.append((f,name,m.start(),j+1))
dead=[]
names=set(n for _,n,_,_ in meths)
for (f,n,s,e) in meths:
    if n in skip: continue
    # uses outside the bodies of methods with the same name
    uses=0
    for g,c in cl.items():
        own=[(s2,e2) for (f2,n2,s2,e2) in meths if f2==g and n2==n]
        for m in re.finditer(r'\b'+re.escape(n)+r'\b', c):
            if not any(s2<=m.start()<e2 for s2,e2 in own): uses+=1
    if uses==0: dead.append((f,n,s,e))
for f,n,s,e in dead: print(f, n, src[f][:s].count('\n')+1, '-', src[f][:e].count('\n')+1)
if REMOVE and dead:
    for f in set(d[0] for d in dead):
        t=src[f]
        spans=sorted([(s,e) for (g,n,s,e) in dead if g==f], reverse=True)
        for s,e in spans:
            # extend start back over contiguous comment lines / attributes directly above
            ls=t.rfind('\n',0,s)+1
            while True:
                pl=t.rfind('\n',0,ls-1)+1
                line=t[pl:ls-1].strip()
                if ls>0 and ((line.startswith('//') and not line.startswith('// ----') and not line.startswith('// ====')) or line.startswith('[')): ls=pl
                else: break
            le=t.find('\n',e); le=len(t) if le<0 else le+1
            if t[le:].startswith('\n') and t[ls-2:ls]=='\n\n': le+=1
            t=t[:ls]+t[le:]
        open(f,'w',encoding='utf-8').write(t)
