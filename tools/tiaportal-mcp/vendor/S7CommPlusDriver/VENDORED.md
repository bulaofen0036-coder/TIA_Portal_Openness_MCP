# S7CommPlusDriver（第三方，LGPL-3.0）

- 上游：thomas-v2/S7CommPlusDriver（C#，S7-1200/1500 的 S7CommPlus + TLS 符号访问，可读优化块）。许可证见本目录 `LICENSE`（LGPL-3.0）。
- **本份有改动**（LGPL 要求注明，对外声明在仓库根目录 `third-party/NOTICE.md`「修改说明」）：
  - `src/S7CommPlusDriver/Net/S7Client.cs` 的 `RunThread` 加异常兜底，畸形报文不再在后台线程崩掉整个引擎进程；
  - `S7Client.Disconnect` 等接收线程改为有时限，并新增强制断开 `Abort`（连接层 `S7CommPlusConnection.Abort` 转给它），供引擎在超时后收回连接。
  改动处注释「TiaMcpServer 修改」。
- 只带了编驱动需要的部分：`src\S7CommPlusDriver`（不含 bin/obj、x86 OpenSSL）、`src\Zlib.net`、`S7CommPlusLib.csproj`、`LICENSE`、`README.md`。
- 用法：`S7CommPlusLib.csproj` 单独编成 `S7CommPlusDriver.dll`，引擎以 ProjectReference **动态链接**（LGPL 要求可替换），源码不并进引擎程序集。
- TLS 依赖 OpenSSL 3（Apache-2.0）：`src\S7CommPlusDriver\OpenSSL-dll-x64\libcrypto-3-x64.dll` / `libssl-3-x64.dll`，由引擎 csproj 拷到 exe 旁边。
- 引擎只用它的只读接口：`Connect` / `Browse` / `ReadTags` / `Disconnect` / `Abort`（见 `src\TiaMcpServer\Runtime\S7PlusSymbolReader.cs`，离线用例守着不许出现写接口）。
- 驱动会往 `Console` 打印诊断行；引擎走 stdio MCP，调用期间由 `S7PlusSymbolReader` 把 `Console.Out` 临时转去日志，直接调驱动会污染 MCP 输出。
- 上游 README 自述「开发阶段，不建议用于生产」。
