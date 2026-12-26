$ErrorActionPreference = "SilentlyContinue"
$dllPath = Join-Path $env:LOCALAPPDATA "Programs\Axplorer\engine\axplorer_engine.dll"
if (-not (Test-Path $dllPath)) {
    $dllPath = "c:\Users\ASHUTOSH SINGH\Axplorer\engine\axplorer_engine.dll"
}

$shell = New-Object -ComObject Shell.Application
function Measure-ShellMs([string]$path, [int]$runs = 3) {
    $null = $shell.NameSpace($path).Items()
    $times = @()
    $cnt = 0
    for ($i = 0; $i -lt $runs; $i++) {
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $items = $shell.NameSpace($path).Items()
        $c = 0
        foreach ($it in $items) { $c++ }
        $sw.Stop()
        $times += $sw.Elapsed.TotalMilliseconds
        $cnt = $c
    }
    $sorted = $times | Sort-Object
    return [pscustomobject]@{ Ms = $sorted[[int]($runs / 2)]; Count = $cnt }
}

$shProfile = Measure-ShellMs $env:USERPROFILE 3
$shSys32   = Measure-ShellMs "C:\Windows\System32" 3
$shWinSxS  = Measure-ShellMs "C:\Windows\WinSxS" 3
$shDrives  = Measure-ShellMs "shell:MyComputerFolder" 3

$pAxil = "C:\Users\ASHUTOSH SINGH\GitHub\irealashu\Axil\axil-lang"
$swSearch = [System.Diagnostics.Stopwatch]::StartNew()
$psHits = @(Get-ChildItem -Path $pAxil -Recurse -Filter "*axil*" -ErrorAction SilentlyContinue).Count
$swSearch.Stop()
$psSearchMs = $swSearch.Elapsed.TotalMilliseconds

$swSt = [System.Diagnostics.Stopwatch]::StartNew()
$psAll = Get-ChildItem -Path $pAxil -Recurse -File -ErrorAction SilentlyContinue
$null = ($psAll | Measure-Object -Property Length -Sum).Sum
$swSt.Stop()
$psStatsMs = $swSt.Elapsed.TotalMilliseconds

$hashTarget = Join-Path $env:LOCALAPPDATA "Programs\Axplorer\Axplorer.exe"
$swHash = [System.Diagnostics.Stopwatch]::StartNew()
$null = Get-FileHash -Path $hashTarget -Algorithm SHA256
$swHash.Stop()
$psHashMs = $swHash.Elapsed.TotalMilliseconds

python -c "
import ctypes, time, os

dll = ctypes.CDLL(r'$dllPath')
dll.axil_list_nt.argtypes = [ctypes.c_wchar_p, ctypes.c_void_p, ctypes.c_int64, ctypes.c_void_p, ctypes.c_int64]
dll.axil_list_nt.restype = ctypes.c_int64
dll.axil_drives.argtypes = [ctypes.c_void_p, ctypes.c_void_p]
dll.axil_drives.restype = ctypes.c_int64
dll.axil_folder_stats.argtypes = [ctypes.c_wchar_p, ctypes.c_void_p, ctypes.c_void_p]
dll.axil_folder_stats.restype = ctypes.c_int64
dll.axil_deep_search_w.argtypes = [ctypes.c_wchar_p, ctypes.c_wchar_p, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_int64]
dll.axil_deep_search_w.restype = ctypes.c_int64
dll.axil_hash_file_w.argtypes = [ctypes.c_wchar_p, ctypes.c_void_p, ctypes.c_void_p]
dll.axil_hash_file_w.restype = ctypes.c_int64

nt_buf = (ctypes.c_byte * 1048576)()
out_buf = (ctypes.c_byte * (8 * 1024 * 1024))()
scr_2m = (ctypes.c_byte * (2 * 1024 * 1024))()

def med(fn, runs=5):
    fn()
    ts = []
    res = None
    for _ in range(runs):
        t0 = time.perf_counter()
        res = fn()
        ts.append((time.perf_counter() - t0) * 1000)
    ts.sort()
    return ts[runs // 2], res

dll_sz = os.path.getsize(r'$dllPath')
print(f'=== AXPLORER (AXIL STAGE 8 DLL: {dll_sz:,} B) vs WINDOWS EXPLORER ===')
rows = [
    ('User Profile', os.environ['USERPROFILE'], float('$($shProfile.Ms)')),
    ('Windows\\System32', r'C:\Windows\System32', float('$($shSys32.Ms)')),
    ('Windows\\WinSxS', r'C:\Windows\WinSxS', float('$($shWinSxS.Ms)')),
]
for label, path, win_ms in rows:
    ax_ms, cnt = med(lambda p=path: dll.axil_list_nt(p, nt_buf, len(nt_buf), out_buf, len(out_buf)))
    print(f'{label:<18} | Axplorer Axil: {ax_ms:6.2f} ms ({cnt:5d} items) | Win Explorer: {win_ms:7.2f} ms | Speedup: {win_ms/ax_ms:6.2f}x')

out_dr = (ctypes.c_byte * 1024)()
scr_dr = (ctypes.c_byte * 256)()
dr_ms, nd = med(lambda: dll.axil_drives(out_dr, scr_dr))
win_dr = float('$($shDrives.Ms)')
lbl = 'Drives / This PC'
print(f'{lbl:<18} | Axplorer Axil: {dr_ms:6.2f} ms ({nd:5d} drives)| Win Explorer: {win_dr:7.2f} ms | Speedup: {win_dr/dr_ms:6.2f}x')

sr_ms, hits = med(lambda: dll.axil_deep_search_w(r'$pAxil', 'axil', scr_2m, out_buf, len(out_buf)))
ps_sr = float('$psSearchMs')
lbl = 'Deep Search'
print(f'{lbl:<18} | Axplorer Axil: {sr_ms:6.2f} ms ({hits:5d} hits)  | PowerShell  : {ps_sr:7.2f} ms | Speedup: {ps_sr/sr_ms:6.2f}x')

out_st = (ctypes.c_uint64 * 3)()
st_ms, _ = med(lambda: dll.axil_folder_stats(r'$pAxil', scr_2m, out_st))
ps_st = float('$psStatsMs')
lbl = 'Folder Stats'
print(f'{lbl:<18} | Axplorer Axil: {st_ms:6.2f} ms ({out_st[0]:5d} files) | PowerShell  : {ps_st:7.2f} ms | Speedup: {ps_st/st_ms:6.2f}x')

hinfo = (ctypes.c_uint64 * 2)()
hs_ms, _ = med(lambda: dll.axil_hash_file_w(r'$hashTarget', nt_buf, hinfo))
ps_hs = float('$psHashMs')
lbl = 'File Hash'
print(f'{lbl:<18} | Axplorer Axil: {hs_ms:6.2f} ms ({hinfo[1]:,} B) | PowerShell  : {ps_hs:7.2f} ms | Speedup: {ps_hs/hs_ms:6.2f}x')

ctypes.windll.kernel32.FreeLibrary(ctypes.c_void_p(dll._handle))
"

Write-Host "`n=== LIVE MEMORY FOOTPRINT ==="
$ax = Get-Process Axplorer -ErrorAction SilentlyContinue | Select-Object -First 1
$ex = Get-Process explorer -ErrorAction SilentlyContinue | Sort-Object WorkingSet64 -Descending | Select-Object -First 1
if ($ax) { Write-Host ("Axplorer.exe       : {0} MB Working Set ({1} MB Private)" -f [math]::Round($ax.WorkingSet64/1MB,1), [math]::Round($ax.PrivateMemorySize64/1MB,1)) }
if ($ex) { Write-Host ("explorer.exe       : {0} MB Working Set ({1} MB Private)" -f [math]::Round($ex.WorkingSet64/1MB,1), [math]::Round($ex.PrivateMemorySize64/1MB,1)) }
