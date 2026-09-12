"""scratch: run regen-initializers.sh with the absolute DLR path it needs."""
import subprocess, os
os.environ['DOTNET_ROOT'] = '/usr/local/dotnet'
os.environ['PATH'] = '/usr/local/dotnet:' + os.environ['PATH']
os.environ['DLR_SOURCE_DIR'] = '/root/workspace/dlr/src/core'
r = subprocess.run(['bash', './regen-initializers.sh'], capture_output=True, text=True)
print('rc', r.returncode)
print(r.stdout[-3000:])
print('STDERR', r.stderr[-3000:])
