# 第三方组件声明 / Third-party notices

引擎（`runtime\v21`、`runtime\v20`）随附以下第三方组件。它们以**独立文件**的形式随附（未合并进引擎主程序），可以被替换。
The engine (`runtime\v21`, `runtime\v20`) ships the following third-party components as **separate files** (not merged
into the engine executable); they can be replaced by the user.

| 组件 Component | 随包文件 Files | 许可 License | 上游 Upstream |
|---|---|---|---|
| S7CommPlusDriver | `S7CommPlusDriver.dll` | GNU LGPL v3（`LGPL-3.0.txt`，它引用的 GNU GPL v3 见 `GPL-3.0.txt`） | https://github.com/thomas-v2/S7CommPlusDriver |
| Zlib.net（S7CommPlusDriver 内含 / bundled in S7CommPlusDriver） | 编进 `S7CommPlusDriver.dll` | BSD 风格（`Zlib.net-BSD.txt`） | ComponentAce |
| OpenSSL 3.0.8 | `libcrypto-3-x64.dll`, `libssl-3-x64.dll` | Apache License 2.0（`OpenSSL-Apache-2.0.txt`） | https://www.openssl.org/ |

## 源码 / Source code（LGPL v3 §4(d) / GPL v3 §6）

S7CommPlusDriver 的完整对应源码（引擎实际编译所用的版本）在本仓库 `tools/tiaportal-mcp/vendor/S7CommPlusDriver/`，
发布包里同样带着。用户可以修改该库、用 `S7CommPlusLib.csproj` 重新编译并替换 `S7CommPlusDriver.dll`；引擎通过普通的程序集引用动态加载它。
The complete corresponding source of S7CommPlusDriver (the exact version the engine is built with) is in this repository
under `tools/tiaportal-mcp/vendor/S7CommPlusDriver/` and in the release package. You may modify the library, rebuild it
with `S7CommPlusLib.csproj` and replace `S7CommPlusDriver.dll`; the engine loads it as an ordinary referenced assembly at
run time.

## 修改说明 / Modifications（LGPL v3 §2）

S7CommPlusDriver 在上游基础上有以下修改，修改处有注释「TiaMcpServer 修改」或「TiaMcpServer 新增」：
S7CommPlusDriver differs from upstream as follows; changed places are marked "TiaMcpServer 修改" / "TiaMcpServer 新增":

- 2026-10-18 `src/S7CommPlusDriver/Net/S7Client.cs`：接收线程 `RunThread` 加异常兜底——畸形 / 截断报文在后台线程抛出的异常
  不再结束整个宿主进程，改为记录错误码并停止接收线程。
  The receive thread `RunThread` now catches exceptions (malformed / truncated packets) instead of letting them terminate
  the host process; it records an error code and stops the receive loop.
- 2026-11-02 `src/S7CommPlusDriver/Net/S7Client.cs`：接收循环的停止标志改为 `volatile`；`Disconnect` 等接收线程最多 3 秒
  （原来无时限）；新增 `Abort()` 强制断开（不等接收线程、不发报文）。
  The receive-loop stop flag is now `volatile`; `Disconnect` waits at most 3 s for the receive thread (was unbounded);
  new `Abort()` closes the connection immediately without waiting or sending.
- 2026-11-02 `src/S7CommPlusDriver/S7CommPlusConnection.cs`：新增 `Abort()`，转给 `S7Client.Abort()`。
  New `Abort()`, forwarding to `S7Client.Abort()`.
