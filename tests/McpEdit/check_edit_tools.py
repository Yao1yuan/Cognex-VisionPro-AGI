"""MCP-level checks of the direct-edit tools on a fresh ToolBlock, through the built driver.

Builds Task(InputImage) -> Blob -> Outputs.Count with the argument forms agents use first, checks
that a failed binding keeps the project loaded, and runs vpp_run_series on an image database.
No customer project is opened. Usage: python check_edit_tools.py [path\\to\\VppDriver.exe]
"""
import json, os, subprocess, sys, tempfile, shutil

HERE = os.path.dirname(os.path.abspath(__file__))
DRIVER = sys.argv[1] if len(sys.argv) > 1 else os.path.join(HERE, '..', '..', 'VppDriver', 'bin', 'x64', 'Release', 'VppDriver.exe')
WORK = tempfile.mkdtemp(prefix='mcp-edit-')
VPP = os.path.join(WORK, 'task.vpp')
IDB = os.path.join(WORK, 'spots.idb')

# An empty ToolBlock "Task" with an image input, and an image database with 1, 2 and 3 bright squares.
MAKE = r'''
$ref = 'C:\Program Files\Cognex\VisionPro\ReferencedAssemblies'
foreach ($n in 'Cognex.VisionPro.Core', 'Cognex.VisionPro', 'Cognex.VisionPro.ImageFile', 'Cognex.VisionPro.ToolGroup') { [void][Reflection.Assembly]::LoadFrom("$ref\$n.dll") }
function Spots([int]$count) {
    $img = New-Object Cognex.VisionPro.CogImage8Grey 80, 20
    for ($y = 0; $y -lt 20; $y++) { for ($x = 0; $x -lt 80; $x++) {
        $on = ($y -ge 5 -and $y -lt 15 -and ($x % 20) -ge 5 -and ($x % 20) -lt 15 -and [math]::Floor($x / 20) -lt $count)
        $img.SetPixel($x, $y, $(if ($on) { 255 } else { 0 })) } }
    return $img
}
$file = New-Object Cognex.VisionPro.ImageFile.CogImageFile
$file.Open('IDB', [Cognex.VisionPro.ImageFile.CogImageFileModeConstants]::Write)
foreach ($n in 1, 2, 3) { $file.Append((Spots $n)) }
$file.Close()
$block = New-Object Cognex.VisionPro.ToolBlock.CogToolBlock
$block.Name = 'Task'
$block.Inputs.Add((New-Object Cognex.VisionPro.ToolBlock.CogToolBlockTerminal('InputImage', [Cognex.VisionPro.ICogImage])))
$block.Inputs.Item('InputImage').Value = (Spots 2)
[Cognex.VisionPro.CogSerializer]::SaveObjectToFile($block, 'VPP')
'''.replace('IDB', IDB).replace('VPP', VPP)
subprocess.run(['powershell', '-NoProfile', '-Command', MAKE], check=True)

passed = 0
def check(ok, name):
    global passed
    if not ok: raise SystemExit('FAIL: ' + name)
    passed += 1
    print('PASS: ' + name)

p = subprocess.Popen([DRIVER, VPP], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, cwd=WORK)
n = [0]
def rpc(method, params):
    n[0] += 1
    p.stdin.write((json.dumps({'jsonrpc': '2.0', 'id': n[0], 'method': method, 'params': params}) + '\n').encode()); p.stdin.flush()
    return json.loads(p.stdout.readline())['result']
def tool(name, **args):
    r = rpc('tools/call', {'name': name, 'arguments': args})
    return r['content'][0]['text'], r['isError']

try:
    rpc('initialize', {'protocolVersion': '2024-11-05', 'capabilities': {}, 'clientInfo': {'name': 'check', 'version': '1'}})
    names = [t['name'] for t in rpc('tools/list', {})['tools']]
    check('vpp_run_series' in names, 'tools/list offers vpp_run_series in direct-edit mode')

    text, err = tool('vpp_add_terminal', parent_name='Task', tool_type='Output', new_tool_name='Count', args=['System.Int32'])
    check(not err and 'output terminal' in text, 'Output terminal from parent "Task" and tool_type "Output": ' + text)
    text, err = tool('vpp_add_terminal', parent_name='Task.Outputs', tool_type='Cognex.VisionPro.ToolBlock.CogToolBlockTerminal', new_tool_name='Area', args=['System.Double'])
    check(not err, 'legacy form Task.Outputs + full type still works: ' + text)
    text, err = tool('vpp_add_terminal', parent_name='Task', tool_type='Output', new_tool_name='Count', args=['System.Int32'])
    check(err and 'already has' in text, 'a duplicate terminal is refused')
    text, err = tool('vpp_add_terminal', parent_name='Task', tool_type='CogToolBlockTerminal', new_tool_name='X', args=['System.Int32'])
    check(err and 'tool_type = "Input" or "Output"' in text, 'an unusable form explains the expected arguments')

    text, err = tool('vpp_add_tool', parent_name='Task', tool_type='CogBlobTool', new_tool_name='Spots')
    check(not err, 'add a Blob tool: ' + text)
    for path, value in [('RunParams.SegmentationParams.Mode', 'HardFixedThreshold'), ('RunParams.SegmentationParams.Polarity', 'LightBlobs'),
                        ('RunParams.SegmentationParams.HardFixedThreshold', '128'), ('RunParams.ConnectivityCleanup', 'None')]:
        text, err = tool('vpp_set_property', tool_name='Spots', path=path, value=value)
        check(not err, f'set {path} = {value}')

    text, err = tool('vpp_add_binding', args=['Task', 'Inputs.InputImage', 'Spots', 'InputImage'])
    check(not err, 'bind Task Inputs.InputImage -> Spots.InputImage without target_name: ' + text)
    text, err = tool('vpp_add_binding', args=['Task', 'Inputs.NoSuchInput', 'Spots', 'InputImage'])
    check(err and 'no input terminal' in text, 'an unknown terminal is refused before binding')
    text, err = tool('vpp_add_binding', args=['Task', 'Inputs.InputImage', 'Spots', 'NoSuchProperty'])
    check(err and 'reloaded' in text, 'an invalid destination path fails and reports the reload: ' + text[:160])
    text, err = tool('vpp_snapshot')
    snapshot = json.loads(text)
    spots = next(n for n in snapshot['nodes'] if n['name'] == 'Spots')
    check(not err and len(spots['bindings']) == 1, 'after the failure the project is still loaded with the earlier binding')
    text, err = tool('vpp_add_binding', target_name='Task', args=['Spots', 'Results.GetBlobs().Count', 'Task', 'Outputs.Count'])
    check(not err and 'not available yet' in text, 'a result binding before the first run is kept with a note: ' + text[:200])

    text, err = tool('vpp_run_tool', tool_name='Task', confirm_external=True)
    check(not err, 'run Task on the stored image')
    text, err = tool('vpp_get_property', tool_name='Spots', path='Results.GetBlobs().Count')
    check(not err and text.strip().endswith('2'), 'get_property reads Results.GetBlobs().Count: ' + text.strip()[-60:])
    text, err = tool('vpp_get_property', tool_name='Spots', path='Results.GetBlobs().Item[0].Area')
    check(not err and '100' in text, 'get_property reads Results.GetBlobs().Item[0].Area: ' + text.strip()[-60:])
    text, err = tool('vpp_get_property', tool_name='Spots', path='Run()')
    check(err or 'not found' in text, 'a path cannot call Run(): ' + text.strip()[:80])

    text, err = tool('vpp_run_series', tool_name='Task', images=IDB, confirm_external=False)
    check(err and 'confirm_external' in text, 'run_series needs confirm_external')
    text, err = tool('vpp_run_series', tool_name='Task', images=IDB, confirm_external=True)
    series = json.loads(text)
    check(not err and [r['outputs']['Count'] for r in series['runs']] == [1, 2, 3], 'run_series on the database gives Count 1, 2, 3')
    text, err = tool('vpp_run_tool', tool_name='Task', confirm_external=True)
    text, err = tool('vpp_get_property', tool_name='Spots', path='Results.GetBlobs().Count')
    check(text.strip().endswith('2'), 'the stored input is restored after the series')
finally:
    p.stdin.close()
    p.wait(30)
    shutil.rmtree(WORK, ignore_errors=True)

# Review mode must not offer the series runner.
manifest = json.load(open(os.path.join(os.path.dirname(DRIVER), 'review-tools.json')))
check('vpp_run_series' not in manifest, 'vpp_run_series is not in the review manifest')
print(f'{passed} checks passed.')
