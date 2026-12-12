# SOS 线协议（自研客户端）— 抓包归约表

> 本文件在两个仓各存一份，内容必须逐字一致：TestStudio `docs/sos-wire-protocol.md`、
> pbc-tool `docs/sos-wire-protocol.md`。改一处就把另一处覆盖过去。
>
> 目标：SoSModule 与 pbc-tool 只走一套自研实现（裸 socket 直连 SOS Server），不依赖任何官方命令行客户端。
> 协议事实**全部来自实测抓包**（2026-10-31，测试服 `192.168.126.134:7555`，VSS6 数据库 `E1.数采网关`），
> 采集脚本与原始帧留在 `C:\temp\sos-capture\`（`cap.py` + `frames/*.json`）。
> 实现：TestStudio 侧 `src/Tools/Services/SosWireClient.cs`（协议层）、`SosNativeCommand.cs`（命令层）；
> pbc-tool 侧 `pbc_tool/soswire.py`（协议层 + 命令层合体）。

## 1. 帧格式

```
NNN\r\n                       状态码（3 位）
Key:Value\r\n                 头，若干条；**冒号后不能带空格**（带了服务器回无 Error-ID 的 400）
\r\n                          空行结束头
<Content-Length 字节的体>      二进制或文本
```

- 头与文本体编码都是 **GBK(936)**；文件名、项目名都是中文，必须 GBK 编解码，不能用 UTF-8。
- 请求的方向是「客户端先发」；**唯一例外是登录横幅 200**，连上就由服务器主动推。
- 头里 `Content-Length` 必须与实际体字节数一致（压缩时是**压缩后**长度）。

## 2. 请求码 → 响应码（实测）

| 语义 | 请求 | 关键请求头 | 响应 | 备注 |
|---|---|---|---|---|
| 登录 | 100 | `Protocol-Version:2.0`、`Database`、`Username`、`Password` | 300（`Hash`、`VSS6 Build`） | Database 必须是横幅里那串 ini 路径，不是别名 |
| 目录树 | 101 | `Project`、`Use-Compression` | 201 | 体以**根项目裸名**开头，之后每行一个裸名，**空行 = 回上一层** |
| 文件清单 | 102 | `Project` | 202 | 每条记录 `名\r\n版本\r\n日期\r\n` + 空行；被签出时日期后多一行签出人。**只列本级**，`Recursive:Yes` 实测无效 |
| 建项目/建目录 | 103 | `Project`、`Log` | 300 / 409 | 409 = 已存在（按「警告不算失败」处理）；建子目录就是 103 一个新路径 |
| 添加文件 | 104 | `Project`、`File`（**裸名**）、`Log`、`Original-Size`、体=zlib(内容) | 303 | 响应头回 `Project`/`File`/`Date` |
| 取单文件 | 105 | `Project`、`File`、[`Version`] | 203 | 不带 `Version` 取最新版；`Revision`/`Label` 头会被忽略 |
| 签出 | 106 | `Project`、`File` | 304 | 只上锁**不返回内容**，取内容要另发 105（官方客户端也是 105→106）。**已锁的文件再发 106 一律回 410**（连自己锁的也这样说），所以签出前必须先看 102/112 的签出人，别靠重试 |
| 撤销签出 | 107 | `Project`、`File` | 302 | 随后再发 105 把最新版写回本地。没被锁时回 402（`文件或项目未被锁定`），撤锁前同样先看 102 |
| 版本历史 | 108 | `Project`、`File` | 204 | 体按空行分块：`版本\r\n用户\r\n日期\r\n备注\r\n\r\n` |
| 打标签 | 109 | `Project`、`Log`、`Label` | 300 | |
| 签入 | 110 | `Project`、`File`、`Log`、`Original-Size`、体=zlib(内容) | 301 | |
| 整项目取 | 111 | `Project`、[`Recursive:Yes`] | 203 × N + 300 | 所有 203 的 `Response-To` 都指向同一 mid，最后一枚 300 收尾 |
| 文件信息 | 112 | `Project`、`File` | 205 | 版本/日期/锁定人都在**头**里（`Version`/`Date`/`Locked-By`），无体 |
| 删除 | 113 | `Project`、[`File`]、[`Permanent:Yes`] | 300 | 不带 `File` = 删项目 |
| 改名 | 114 | `Project`（**改名前完整路径**）、`Name`（新名字） | 300 | |
| 共享文件 | 116 | `Project`、`File`、`Share-Project` | 203（单个，无收尾 300） | 203 里回的是共享到目标项目后的副本内容 |
| 共享项目 | 125 | `Project`、`Share-Project` | 203 × N + 300 | |
| 已删文件列表 | 126 | `Project` | 208 | 头带 `Num-Files`/`Num-Deleted-Files`/`Num-Projects`/`Version`/`Date`；体是**每行一个裸文件名**，无删除人/时间 |
| 恢复（撤销删除） | 127 | `Project`、`File` | **恒 300** | 见下方坑 6：文件不存在、项目不存在也回 300，**不能拿 300 当成功判据** |
| 彻底销毁 | 128 | `Project`、`File` | 300 / 421 | 只认已删列表里的文件；对在线文件或不存在目标回 421 |
| 退出 | 199 | 仅 `Message-ID` | **无响应** | 发完服务器直接断链 |

另有三个码实测存在、客户端暂未接入：`115 → 203` 取文件（按标签/物理版）、`117 → 206` 项目级历史、
`122 → 207` 锁清单（体是 `用户\r\n完整路径\r\n` 重复）。

错误响应：`400` 通用失败、`401 NoSuchFileOrProject`、`402` 未锁定、`403` 认证失败、
`409 Already Exists`、`410` 被他人锁定、`416` ini 无效、`420` 库打不开。失败体里是文字原因，可能带 `Error-ID` 头。

## 3. 消息关联与压缩

- 请求带 `Message-ID`（十进制自增）；响应的 `Response-To` 回填同一个值。
  服务器自己的 `Message-ID` 是 8 位十六进制（如 `00000002`），**不能拿它跟请求号比**。
- 连接建立后服务器先推一枚 200 横幅；请求的响应里也会混入 200（`Response-To` 为空）——按 `Response-To` 过滤即可。
- `Use-Compression:YES` 时：请求体（104/110）与响应体都是 **zlib**（不是 gzip），响应另带 `Original-Size`，
  解压后必须与它对上，否则判为传输损坏。

## 4. 与官方命令行客户端的差异（有意为之）

1. **101 的 Project 直接给子项目**：服务器会返回以该子项目为根的小树（首行是裸名）。
   官方客户端的做法是每次先 `101 Project:$/` 拉全树再本地过滤，两者都可用；自研客户端取「直接给子项目」。
2. **102 不递归**：`Recursive:Yes` 实测只回本级文件。要整树就必须 101 逐层展开再逐项目 102。
3. **项目级签出/签入/撤销**：官方客户端 4.1 在 `CheckOutProject` 上发完 101+102 就**访问违规崩溃**
   （exit `3221225477`），所以自研客户端改成「客户端按目录树展开，逐文件 105+106 / 110 / 107」。
4. **`GetDeletedList` / `Undelete` 在官方客户端里是坏的**：实测 4.1 对这两条**一发帧都不发**
   就挂死到超时。线协议码（126/127/128）是用「指令码扫描 + 状态变化验证」反推出来的，
   不在官方客户端的路径上——所以这三条**只有自研实现，没有对照**。
5. **彻底销毁不走 `113 + Permanent:Yes`**：对已软删的文件再发 `113 + Permanent:Yes` 回 401。
   真正的销毁指令是 **128**，且只作用于已删列表里的文件（对在线文件回 421）。
   自研的 `Delete(permanent:true)` 因此是「先 113 软删（401 视为已删过）→ 再 128 销毁」两步。
6. **127 的 300 不可信（最坑的一条）**：恢复不存在的文件、甚至不存在的项目，服务器照样回 300，
   光看状态码必然"假成功"。自研客户端在发 127 之前先发 126 校验目标是否真在已删列表里，
   不在就本地抛 421，不发请求。**任何"恢复成功"的 UI 提示都必须建立在这个校验之上。**

## 5. 结构化数据直出，没有文本往返

协议层解析一次就把结构交出去，上层不再「拼文本 → 再解析回结构」：

| 数据 | 协议层出口 | 结构 |
|---|---|---|
| 目录树 | 201 体 → `SosWireClient.ParseTree` / `soswire.parse_tree_body` | `Path` / `Name` / `Parent` / `Depth` |
| 文件清单 | 202 体 → `ParseFiles` / `parse_files_body` | `Name` / `Version` / `Date` / `LockedBy` |
| 版本历史 | 204 体 → `ParseHistory` / `parse_history_body` | `Version` / `User` / `Date` / `Note` |
| 文件信息 | 205 头 → 直接取 `Version` / `Date` / `Locked-By` | 三个标量，无体 |
| 已删列表 | 208 体 → 逐行裸文件名 | 文件名列表 |

- **WPF 侧**：`SosCommandResult.Data` 承载上述结构化结果，`Output` 只留给人看的日志。
  `SosViewModel` / `ShareFileDialogViewModel` / `DeletedFilesViewModel` 直接取 `Data`，
  不再有 `ParseProjectTree` / `ParseFileList` / `ParseHistory` / `ParseFileInfoOutput` / `ParseDeletedList`。
- **pbc-tool 侧**：`sos.project_tree()` / `sos.file_list()` 返回的就是结构，`sosindex` 与 `webapp` 直接取用。

历史遗留的 `Printing Tree for:` / 「三行一条」/ `Key: Value` 那套文本形态，以及围着它写的解析器，已全部删除。

## 6. 官方命令行客户端已彻底移除

子进程执行路径、`SosConfig.SosCmdPath`、`SosConfig.UseNativeClient` 开关**全部删除**。
`SosConfig.SosHome` 现在只用于「打开官方 GUI」定位 `sos.exe`，与命令执行无关。

`SosCommandService.ExecuteAsync` 现在只有一行：

```csharp
private Task<SosCommandResult> ExecuteAsync(string command, Dictionary<string, string?> parameters, bool skipAuth = false)
    => Task.Run(() => SosNativeCommand.Execute(Config, command, parameters, skipAuth));
```

配套改动：
- 两个配置页（SoSModule / TestModule）的「官方 CLI 路径」输入框与浏览按钮 → 换成「SOS Home」，
  它只用于定位 `sos.exe`。
- `SosErrorMapper`（把命令行退出码/输出正则映射成中文）随之删除，错误文案统一走
  `SosWireClient.Codes`（服务器返回码 → 中文）。
- 旧 `config.json` 里残留的 `SosCmdPath` / `UseNativeClient` 键由 Newtonsoft 默认忽略，
  下次保存时自然消失，不需要迁移脚本。

## 7. 两端实现对照（WPF / pbc-tool）

协议层是同一份事实，命令层一一对应：

| | TestStudio (WPF) | pbc-tool (Python) |
|---|---|---|
| 协议层 | `src/Tools/Services/SosWireClient.cs` | `pbc_tool/soswire.py`（协议 + 命令合体） |
| 命令层 | `SosNativeCommand.cs`（24 条命令） | `soswire.exec_command` / `dispatch`（同样 24 条） |
| 上层 | `SosCommandService` → VM | `sos.run()` / `sos.py` 的结构化包装 → webapp |
| 写操作保护 | 无（任何服务器都能写） | `sos.write_allowed()`，默认只放行测试服 `192.168.126.134:7555` |
| 回收站界面 | `FileInfoDialog` 的「Deleted Items」Tab（`Visibility="Collapsed"`，**当前不可见**），命令 `RecoverCommand`/`PurgeCommand` 已接 | 项目树右键「已删除文件」面板（列表 / 恢复 / 彻底销毁） |

**改动协议时必须成对改**，否则两端口径会飘。

## 8. 指令码全表实测（2026-10-31，测试服 192.168.126.134:7555）

方法：一个码一条独立连接（未知码可能不回帧，连接会脏），登录后发**空体**帧，
带 `Project` / `File` 头，观察响应码与 Error-ID。探测脚本见 pbc-tool 的
`tools/sos_code_probe.py`。

**响应码语义（先记住这个，比记指令表有用）：**

| 回码 | 含义 | 判据 |
|---|---|---|
| `407` | **不认识的指令** | 1~99、129~198 里的绝大多数码都是它 |
| `404` | **认识，但缺必需头** | `101/102/105/108/112/113/117/122/126/127` 裸发（不带 `Project`）全是 404；带上就正常 |
| `400` | 头给了但值/组合不对，或帧本身有问题（如冒号后带空格） | `120/121` 带任何头都是 400 |
| `2xx / 3xx` | 成功 | `101→201`、`102→202`、`108→204`、`112→205`、`122→207`、`126→208`、`300` 通用成功、`301` 签入、`303` 加文件、`304` 签出 |

**实测分档：**

- `100~117`：全部已知（登录 / 树 / 清单 / 取文件 / 签出签入 / 历史 / 标签 / 整项目 / 文件信息）。
- `118`、`119`：**服务器收到就关闭连接**（不是 4xx）—— 疑似加密/新协议握手，明文端口不认。
- `120`、`121`：认识，但任何 `Project`/`File`/`ShareTo`/`Label`/`Version` 组合都回 400。
- `122`：锁清单（`207`）。
- `123`、`124`：**回 300，但对任何输入都不校验**——不带 `Project`、指向不存在的项目、
  指向根 `$/` 都是 300；且发完之后 `101`/`102` 的响应体**一个字节都没变**。判定为服务端空实现
  （最像 keep-alive 一类的无参心跳），**不是任何有业务语义的命令**。
- `125`：共享项目（缺 `ShareTo` 时回 404）。
- `129`、`130`：认识，但试遍 `Project`/`File`/`ShareTo`/`Label`/`Version`/`Recursive`/`Username`
  全是 404 —— 缺的是别的必需头（`Deploy-Directory`、`Client-Cookie` 之类，未继续穷举）。
- `131~198`：统一 407。

### 结论：cloak（屏蔽项目）**没有协议指令**

三方面的证据一致：

1. 实测上表 —— 没有任何一条码表现出「按项目记录一个每用户开关」的行为；
2. 官方客户端 `sos.exe` 的**协议头名全集**里只有 Pin 一族
   （`Support-Pin-Status` / `Send-Pin-Status` / `Pin-Status` / `Display Pin Status`），
   **没有任何 Cloak 头**；而 `&Cloak Project` / `&Uncloak Project` 只出现在菜单资源里；
3. 若 cloak 状态来自服务器，客户端的「项目属性 → General」就没法显示它 ——
   而 `101`/`102`/`112` 的响应里没有任何字段承载该状态。

所以官方客户端是**客户端本地标记**：只影响本机的递归操作（取最新版 / 签出 / 签入 /
撤销签出 / 显示差异会跳过 cloak 的项目），对别人不可见，也不上传。

**WPF 侧实现**（与官方行为对齐，不发明协议）：
- 清单：`src/Core/Services/SosCloakStore.cs` → `%APPDATA%\TestStudio\sos-cloak.json`（全局 `$/...` 路径数组）；
- 剪枝点：`SosNativeCommand.EnumerateProjects` —— 所有项目级递归操作都从这里展开，
  在这里 `continue` 掉被屏蔽的子项目，连它的子树都不展开；
- 界面：项目树右键「屏蔽项目 (Cloak) / 取消屏蔽 (Uncloak)」，屏蔽后图标与文字转灰
  （`SosProjectNode.IsCloaked` → `IconColor`/`TextColor`）；`FullPath` 一赋值就同步状态，
  所以重载树不需要额外回填。
