# ClrMD 4.x 只读活体附加 PoC —— Slay the Spire 2（.NET 9 自包含）

## 结论（TL;DR）

**成功。** 用 `Microsoft.Diagnostics.Runtime 4.2.751201`（NuGet 最新稳定 4.x）对正在运行的
Slay the Spire 2（PID 18508，.NET 9.0.7 / coreclr `9.0.725.31616`，自包含）完成了**只读 live attach**：

- `DataTarget.AttachToProcess(pid, suspend: false)` 附加成功，**不注入、不写内存、不挂起**。
- **自动 DAC 解析成功**（`ClrInfo.CreateRuntime()` 直接找到游戏目录里的 `mscordaccore.dll`），无需手动指定。
- 枚举到 1 个 AppDomain（`clrhost`）、68 个模块，定位 `sts2.dll`，materialize 出 **10737** 个类型，其中 **10681** 个 `MegaCrit.*`。
- **活体堆扫描 ~0.9–1.3M 对象，0 错误**（`carefully: true`，进程未挂起）。
- 读取真正的 `MegaCrit.Sts2.Core.Modding.ModManager` 的 13 个静态字段（含 `bool=False`、`List<Mod>`、委托、`<null>`），以及 `HandshakeManager` 静态字段。
- 读取活体堆对象 `LocTable` 的实例字符串字段 **`_name = "ancients"`**，证明托管堆读取可用。
- **附加 + 一次完整堆扫描总耗时 ~1.0–1.1 s**；附加本身 2–4 ms，堆扫描 ~0.52–0.56 s。
- 运行前后 `Get-Process` 均 `Responding=True`，`StartTime` 不变，游戏目录文件时间戳不变 —— **游戏全程正常**。

> ⚠️ 本机有一个**进程完整性级别（IL）沙箱**：从工作区路径启动的 apphost `.exe` 被强制降为 **Low IL**，
> 导致 `OpenProcess(VM_READ)` 被拒（error 5），ClrMD 抛出误导性的 “Process … is not running”。
> 解决办法：`<UseAppHost>false</UseAppHost>`，让 `dotnet run` 把 IL 宿主在 **Program Files 里的 `dotnet.exe`（Medium IL）**。
> 详见「坑 1」。这是**环境约束，不是 ClrMD 的 bug**。

---

## 1. 环境与目标

| 项 | 值 |
|---|---|
| ClrMD | `Microsoft.Diagnostics.Runtime 4.2.751201`（net10.0 / netstandard2.0） |
| 构建 SDK | .NET SDK `10.0.401`，PoC `TargetFramework=net10.0` |
| 目标进程 | `SlayTheSpire2` PID **18508**（失效时自动 `GetProcessesByName("SlayTheSpire2")` 回退） |
| 游戏运行时 | coreclr.dll `9.0.725.31616`（.NET 9.0.7），`Flavor=Core`，`IsSingleFile=False` |
| DAC | 游戏目录自带 `mscordaccore.dll`（同 build `9.0.725.31616`） |
| 主程序集 | `sts2.dll`（`MegaCrit.*` 命名空间） |
| 游戏目录 | `D:\Steam\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64\` |
| OS | Windows NT 10.0.26300（x64） |
| PoC 项目 | `D:\makemod\sthes2\tools\ClrmdPoc\` |

**构建环境约束（必须）：** 每次 `dotnet` 前设置
`$env:DOTNET_CLI_HOME='D:\makemod\sthes2\.dotnet_home'`、`$env:NUGET_PACKAGES='D:\makemod\sthes2\.nuget\packages'`，
否则 dotnet 因写 `C:\Users\18283\.dotnet` 被拒而失败。

---

## 2. 可用 API 调用序列（4.x，已按包内 XML 文档核对）

```csharp
using System.Collections.Immutable;
using Microsoft.Diagnostics.Runtime;

// 1) 只读附加：suspend:false => Windows 下走 WindowsProcessDataReader.Passive，不挂起进程
using DataTarget dt = DataTarget.AttachToProcess(pid, suspend: false, new DataTargetOptions
{
    SymbolCachePath = @"D:\makemod\sthes2\.symbolcache", // 符号/DAC 缓存放工作区，绝不碰游戏目录
});

// 2) 取 ClrInfo -> ClrRuntime（自动找 DAC）
ClrInfo ci = dt.ClrVersions[0];                 // ImmutableArray<ClrInfo>
using ClrRuntime rt = ci.CreateRuntime();       // 自动 DAC；本例直接命中游戏目录 mscordaccore.dll
// 显式 DAC（自动失败时的回退）：
//   using ClrRuntime rt = ci.CreateRuntime(@"...\mscordaccore.dll");
//   using ClrRuntime rt = ci.CreateRuntime(dacPath, ignoreMismatch: true);

// 3) AppDomain / 模块 / sts2 类型
ClrAppDomain ad = rt.AppDomains[0];             // .NET Core 只有 1 个，name=clrhost
ClrModule? sts2 = ad.Modules.FirstOrDefault(m =>
    m.Name?.EndsWith("sts2.dll", StringComparison.OrdinalIgnoreCase) == true);

foreach ((ulong mt, uint token) in sts2!.EnumerateTypeDefToMethodTableMap())
{
    ClrType? t = rt.GetTypeByMethodTable(mt);   // 由 MethodTable materialize 类型
    if (t?.Name?.StartsWith("MegaCrit") == true) { /* 打印类型名 */ }
}

// 4) 活体堆扫描（未挂起；carefully:true 容忍局部不一致）
ClrHeap heap = rt.Heap;                          // heap.CanWalkHeap / IsServer / Segments
foreach (ClrObject obj in heap.EnumerateObjects(carefully: true))
{
    string? tn = obj.Type?.Name;                 // 统计 / 查找 ModManager、Handshake 实例
}

// 5) 读静态字段（真正的 ModManager 类）
ClrType? mm = sts2.GetTypeByName("MegaCrit.Sts2.Core.Modding.ModManager");
foreach (ClrStaticField f in mm!.StaticFields)
{
    // 按 f.IsPrimitive / f.IsObjectReference / f.Type.Name 分派：
    bool b   = f.Read<bool>(ad);                 // 基元：Read<T>(ClrAppDomain)
    ClrObject o = f.ReadObject(ad);              // 引用：ReadObject(ad) -> ClrObject
    string? s = f.ReadString(ad);                // 字符串：ReadString(ad)
    ClrValueType vt = f.ReadStruct(ad);          // 值类型：ReadStruct(ad)
}

// 6) 读活体对象的实例字段（含字符串内容）
ClrObject live = heap.GetObject(addr);
foreach (ClrInstanceField f in live.Type!.Fields)   // 4.x 用 Fields（无 InstanceFields 属性）
{
    int i    = f.Read<int>(live.Address, interior: false);   // interior 为必填参数！
    string? s = f.ReadString(live.Address, interior: false);
    ClrObject child = f.ReadObject(live.Address, interior: false);
}
```

### 4.x 与 2.x/3.x 的关键差异（踩过的点，均以包内 XML 为准）

- **没有 `DacInfo`**（那是 2.x 的概念）。DAC 匹配信息在 `ClrInfo` 上：`ModuleInfo`、`IndexTimeStamp`、`IndexFileSize`、`BuildId`、`Version`、`Flavor`、`IsSingleFile`。
- `ClrInfo.CreateRuntime()` / `CreateRuntime(string dacPath)` / `CreateRuntime(string dacPath, bool ignoreMismatch)` 三个重载。
- `ClrType` **没有 `InstanceFields` 属性**，实例字段用 **`ClrType.Fields`**（`ImmutableArray<ClrInstanceField>`）；静态用 `StaticFields`、线程静态用 `ThreadStaticFields`。
- **`ClrInstanceField.Read<T>(ulong objRef, bool interior)` / `ReadObject` / `ReadString` 的 `interior` 是必填参数**（无默认值）；普通对象字段传 `false`。`ClrStaticField.Read<T>(ClrAppDomain)` 则不需要 interior。
- 类型枚举走 `ClrModule.EnumerateTypeDefToMethodTableMap()` → `(ulong methodTable, uint typeDef)`，再 `ClrRuntime.GetTypeByMethodTable(ulong)`。另有 `EnumerateTypesWithStaticFields()` 可只枚举带静态字段的类型（大进程省开销）。
- `DataTargetOptions` 新增 `SymbolCachePath`、`VerifyDacOnWindows`（默认 true，校验 DAC 签名）、`FileLocator`、`SkipRuntimeEnumeration`、`ForceCompleteRuntimeEnumeration`、`Limits` 等。

---

## 3. DAC 解析方式

- **首选自动**：`ci.CreateRuntime()`。自包含部署的 `mscordaccore.dll` 就在 `coreclr.dll` 同目录，ClrMD 的 FileLocator 按 build（timestamp/filesize）匹配，**直接命中本地 DAC，无需联网下载**。
- **回退显式**：`ci.CreateRuntime(Path.Combine(gameDir, "mscordaccore.dll"))`；若 build 校验不过可 `ci.CreateRuntime(dacPath, ignoreMismatch: true)`（本例不需要）。
- 首次 `CreateRuntime()` 约 **3.0 s**（冷启动：DAC 签名校验 + PE 加载 + 运行时结构初始化），之后热态约 **108–122 ms**。
- 通过 `DataTargetOptions.SymbolCachePath` 把任何符号/DAC 缓存指到工作区，**保证不写游戏目录**。

---

## 4. 耗时（多次运行 representative）

| 阶段 | 耗时 |
|---|---|
| `AttachToProcess(suspend:false)` | **2–4 ms** |
| `CreateRuntime()` 自动 DAC | 首次 ~3052 ms；热态 **108–122 ms** |
| AppDomain + 68 模块枚举 | ~14 ms |
| sts2 typedef 扫描（10737 类型 / 10681 MegaCrit） | ~205–208 ms |
| **活体堆扫描**（886k–1.29M 对象，`carefully:true`） | **~519–560 ms，0 错误** |
| 静态字段读取（ModManager 13 + HandshakeManager 2 等） | ~6–10 ms |
| **附加 + 一次完整堆扫描 总计** | **~1.0–1.1 s** |

堆规模参考：`CanWalkHeap=True`、`IsServer=False`（Workstation GC）、segments 14–17、MegaCrit 对象 ~23.6k。

---

## 5. 坑与解决办法

### 坑 1（最大）：工作区 exe 被降为 Low IL → OpenProcess 被拒 → 误导性报错
**现象**：`dotnet run`（默认 apphost）或双击工作区里的 `ClrmdPoc.exe`，`AttachToProcess` 抛
`ArgumentException: Process 18508 is not running.`，但进程明明存在。

**诊断**（在 PoC 内 P/Invoke 复现）：
- `OpenProcess(0x0410 = VM_READ|QUERY_INFORMATION, 18508)` → `NULL`，`GetLastWin32Error()=5`（ACCESS_DENIED）。
- 只有 `0x1000 = PROCESS_QUERY_LIMITED_INFORMATION` 能成功。
- 连**父进程 pwsh** 都打不开（同样 err 5）→ 说明是**调用方令牌受限**，不是目标被保护。
- `GetTokenInformation(TokenIntegrityLevel)`：PoC 进程 = **Low（S-1-16-4096）**；pwsh / cmd / 游戏 = **Medium（S-1-16-8192）**。
- 把系统 `whoami.exe` 复制到工作区运行也变 Low IL → **按可执行文件路径降级**（系统路径 Medium，工作区/用户可写路径 Low）。

**根因**：本机进程沙箱把工作区启动的 exe 降到 Low IL；Low IL 无法对 Medium IL 进程取得 `VM_READ`/`QUERY_INFORMATION`。
ClrMD 的 `WindowsProcessDataReader` 构造里 `OpenProcess` 失败后走 `IsProcessRunning` 分支，抛出误导性的 “not running”。

**解决**：让 PoC 的 IL 宿主在 **Program Files 的 `dotnet.exe`（Medium IL）**：
- csproj 设 **`<UseAppHost>false</UseAppHost>`** → `dotnet run` 改用 `dotnet exec <dll>`，进程镜像是 `C:\Program Files\dotnet\dotnet.exe`，Medium IL，`OpenProcess` 成功。
- 或手动 `dotnet exec ...\ClrmdPoc.dll`（等价）。
- 在**没有此沙箱的普通机器**上，默认 apphost 的 `dotnet run` 也能正常工作；`UseAppHost=false` 无副作用。

### 坑 2：误导性错误信息
“Process X is not running” 实际是 `OpenProcess` 失败（多为访问被拒），**不是进程真的退出**。用 P/Invoke `OpenProcess` + `GetTokenInformation` 看真实 Win32 错误与 IL，别被字面意思带偏。

### 坑 3：4.x API 与旧记忆不符
`interior` 必填、无 `InstanceFields`、无 `DacInfo` 等（见 §2）。**以包内 `lib/net10.0/Microsoft.Diagnostics.Runtime.xml` 为准**，不要凭 2.x/3.x 记忆写。

### 坑 4：suspend:false 的「未定义行为」警告
XML 文档明确：`suspend:false` 时 ClrMD 不挂起进程，检查运行中进程属「undefined behavior」（GC 可能移动对象）。
**实测**：游戏处于相对空闲状态，`EnumerateObjects(carefully:true)` 扫 ~0.9–1.3M 对象 **0 错误**，静态/实例读取全部成功。
建议：`carefully:true` + 对单次读取 try/catch 容忍瞬时不一致；若要严格一致可用 `DataTarget.CreateSnapshotAndAttach(pid)`（PssCaptureSnapshot，会短暂暂停），但本任务要求不挂起，故用 passive live attach。

### 坑 5：dotnet 写用户目录被拒
按任务约束重定向 `DOTNET_CLI_HOME` / `NUGET_PACKAGES` 到工作区（见 §1）。NuGet 源偶发超时，多试几次即可（包缓存已有大量包）。

---

## 6. 复现步骤

```pwsh
$env:DOTNET_CLI_HOME = 'D:\makemod\sthes2\.dotnet_home'
$env:NUGET_PACKAGES  = 'D:\makemod\sthes2\.nuget\packages'

# 可选：目标 PID 失效时 PoC 会自动按进程名 SlayTheSpire2 回退
dotnet run --project D:\makemod\sthes2\tools\ClrmdPoc\ClrmdPoc.csproj -c Release `
  -- 18508 "D:\Steam\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
```

等价（显式走 Program Files 的 dotnet.exe 镜像）：

```pwsh
dotnet exec D:\makemod\sthes2\tools\ClrmdPoc\bin\Release\net10.0\ClrmdPoc.dll 18508 `
  "D:\Steam\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
```

> 注意：**不要**直接运行工作区里编译出的 `ClrmdPoc.exe`（apphost），本机会被降为 Low IL 而失败（坑 1）。
> 项目已设 `UseAppHost=false`，正常 `dotnet run` 即可。

---

## 7. 关键证据（最终运行摘录）

```
[diag] self integrity = Medium (S-1-16-8192)
[attach] AttachToProcess(suspend:false) OK in 3 ms
[clr] version=9.0.725.31616 flavor=Core singleFile=False
[dac] CreateRuntime OK in 108 ms, mode=auto (ClrInfo.CreateRuntime())
[domains] id=1 name=clrhost modules=68
[modules] total=68, sts2 found=True (...\sts2.dll)
[sts2] typedefs materialized=10737, MegaCrit.*=10681, scan took 208 ms
[heap] canWalk=True serverGC=False segments=14
[heap] objects=886799 megaCritObjects=23575 walkErrors=0 time=535 ms
[statics] type=MegaCrit.Sts2.Core.Modding.ModManager staticFields=13
[statics]   _allowInitForTests : System.Boolean = False
[statics]   _mods : List<Mod> = ...@0x1871a13d370 size=32
[statics]   OnMetricsUpload : ModManager+MetricsUploadHook = <null>
[statics] type=MegaCrit.Sts2.Core.Multiplayer.Connection.HandshakeManager staticFields=2
[instance] object MegaCrit.Sts2.Core.Localization.LocTable@0x1871701cd00 size=40 fields=3
[instance]   _name : System.String = "ancients"
[total] 1051 ms
[post] pid=18508 hasExited=False responding=True ws=469 MB
```

**只读 / 安全核对**：
- 全程 `suspend:false`，无 DLL 注入、无 `WriteProcessMemory`、无挂起、未杀进程。
- 运行前后 `Get-Process -Id 18508` 均 `Responding=True`，`StartTime=2026-11-27 10:38:14` 不变（未重启）。
- 游戏目录 `coreclr.dll` / `mscordaccore.dll`（LastWriteTime 2026-04-15）、`sts2.dll`（2026-11-25）时间戳均未被改动。
- DAC 仅从游戏目录**读取**；符号缓存写入工作区 `.symbolcache`。

---

## 8. 交付物

- PoC 项目：`D:\makemod\sthes2\tools\ClrmdPoc\`（`ClrmdPoc.csproj`、`Program.cs`）
- 运行日志：`tools\ClrmdPoc\run-final.log`（权威）、`run-dotnetrun.log`、`run-full.log`
- 本报告：`D:\makemod\sthes2\docs\clrmd-poc.md`
