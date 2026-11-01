# warn-census.py <publish log> : counts the ILCompiler's trim (IL2xxx) and AOT (IL3xxx) warnings of a
# NativeAOT publish by code, by the assembly the warning is in, and by the API it is about.
#
#   dotnet publish Src/Console/Ruby.Console.csproj ... -p:IronRubyNativeAot=true -p:TrimmerSingleWarn=false > pub.log
#   python3 Util/aot/warn-census.py pub.log
#
# LambdaExpression.Compile() is not among them: it interprets instead of failing.
# Each warning is counted once (MSBuild may print one twice); IL3053/IL2104 ("assembly produced
# warnings") summaries are counted separately because they hide the individual warnings.
import re, sys, collections

CODES = {
    'IL2026': 'RequiresUnreferencedCode member called',
    'IL2046': 'RequiresUnreferencedCode mismatch on override',
    'IL2050': 'P/Invoke with COM marshalling',
    'IL2055': 'MakeGenericType with unknown type arguments',
    'IL2057': 'Type.GetType(string) with a non-constant name',
    'IL2060': 'MakeGenericMethod with unknown method',
    'IL2062': 'unknown value passed to DynamicallyAccessedMembers parameter',
    'IL2067': 'parameter without DynamicallyAccessedMembers flows to annotated one',
    'IL2070': 'this-Type without annotation used for reflection',
    'IL2072': 'return value without annotation flows to annotated location',
    'IL2075': 'reflection on a Type value without annotation',
    'IL2077': 'field without annotation flows to annotated location',
    'IL2080': 'field without annotation used for reflection',
    'IL2090': 'generic parameter without annotation used for reflection',
    'IL2111': 'method with DynamicallyAccessedMembers parameter accessed by reflection',
    'IL3000': 'Assembly.Location is empty in a single-file app',
    'IL3002': 'RequiresAssemblyFiles member called',
    'IL3050': 'RequiresDynamicCode member called',
    'IL3051': 'RequiresDynamicCode mismatch on override',
}

def origin(where, text):
    # the method the warning is in comes first in the text: IronRuby.Builtins.ModuleOps.Of(...): ...
    m = re.match(r"([\w.`<>+]+?)\.[^.(]*\(", text)
    ns = m.group(1) if m else ''
    if ns.startswith('IronRuby'):
        return 'IronRuby'
    if ns.startswith('Microsoft.Scripting') or ns.startswith('Microsoft.Dynamic'):
        return 'DLR'
    if ns.startswith('System') or ns.startswith('Internal') or ns.startswith('Microsoft.'):
        return 'BCL'
    return 'other'

seen = set()
by_code = collections.Counter()
by_origin = collections.defaultdict(collections.Counter)
by_api = collections.defaultdict(collections.Counter)
summaries = collections.Counter()
for line in open(sys.argv[1], errors='replace'):
    m = re.search(r'^(.*?)(\(\d+(?:,\d+)?\))?: (?:Trim analysis |AOT analysis )?warning (IL\d+): (.*?)(?: \[[^\]]*\])?$', line.rstrip())
    if not m:
        continue
    where, lineno, code, text = m.groups()
    key = (where, lineno, code, text)
    if key in seen:
        continue
    seen.add(key)
    if code in ('IL3053', 'IL2104'):
        summaries[where.strip().split('/')[-1] + ' ' + code] += 1
        continue
    by_code[code] += 1
    group = origin(where, text)
    by_origin[code][group] += 1
    # the API the warning is about, without its signature; CallSite<T>.Create is one API for all T
    member = re.search(r"(?:in call to|Using member|Call to|Method) '([^']*)'", text)
    api = re.sub(r'\(.*', '', member.group(1)) if member else '(' + code + ' without a member)'
    api = re.sub(r'^System\.Runtime\.CompilerServices\.CallSite`1<.*>\.', 'System.Runtime.CompilerServices.CallSite`1<T>.', api)
    by_api[api][group] += 1

total = sum(by_code.values())
print(f"{total} distinct trim/AOT warnings")
G = ['IronRuby', 'DLR', 'BCL', 'other']
print(f"{'code':8} {'count':>6} " + ' '.join(f"{g:>8}" for g in G) + "  meaning")
for code, n in by_code.most_common():
    o = by_origin[code]
    print(f"{code:8} {n:6} " + ' '.join(f"{o[g]:8}" for g in G) + f"  {CODES.get(code, '')}")
print()
print(f"{'API the warning is about':66} " + ' '.join(f"{g:>8}" for g in G))
apis = sorted(by_api.items(), key=lambda kv: -sum(kv[1].values()))
for api, c in apis[:30]:
    print(f"{api[-66:]:66} " + ' '.join(f"{c[g]:8}" for g in G))
rest = collections.Counter()
for _, c in apis[30:]:
    rest.update(c)
print(f"{'(%d other APIs)' % len(apis[30:]):66} " + ' '.join(f"{rest[g]:8}" for g in G))
print()
print("LambdaExpression.Compile() never warns: without dynamic code it silently returns an interpreted delegate.")
if summaries:
    print()
    print("per-assembly summary warnings (individual warnings hidden; publish with -p:TrimmerSingleWarn=false):")
    for k, n in summaries.most_common():
        print(f"  {k}")
