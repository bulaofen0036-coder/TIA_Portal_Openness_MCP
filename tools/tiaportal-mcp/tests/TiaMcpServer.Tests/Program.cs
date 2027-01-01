using System;
using System.Collections.Generic;

namespace TiaMcpServer.Tests
{
    /// <summary>
    /// 最小离线自检套件的入口。不连 TIA Portal，不碰注册表，跑得起 dotnet 就跑得起它。
    ///
    /// 它盯的是一类特定的缺陷：**从上线起就没生效过的检查**。
    /// 这类东西的共同点是「不响的报警器和没装的报警器长得一模一样」——
    /// 靠人读代码发现不了，只有会失败的用例盯得住。所以每组用例里都放了反向哨兵：
    /// 正常输入必须照旧通过，否则说明这次是把功能改坏了而不是把检查修好了。
    ///
    /// ⚠️ 用 `dotnet run` 驱动，别用 `dotnet test`（见 csproj 里的说明）。
    /// </summary>
    internal static class Program
    {
        private static int _pass;
        private static int _fail;
        private static int _skip;

        private static void Check(bool ok, string what)
        {
            if (ok)
            {
                _pass++;
            }
            else
            {
                _fail++;
                Console.WriteLine("  FAIL: " + what);
            }
        }

        /// <summary>
        /// 用例依赖仓外/仓内布局才拿得到的东西（如引擎源码）。拿不到就明确跳过并计数：
        /// 「少跑了一批」和「全过了」必须在汇总行里长得不一样，否则换台机器跑
        /// 就是个永远不响的报警器。
        /// </summary>
        private static void Skip(string what, string why)
        {
            _skip++;
            Console.WriteLine("  SKIP: " + what + "  <- " + why);
        }

        private static int Main()
        {
            Console.WriteLine("== 「执行 JSON 检查」不许是复述已知事实的同义反复 ==");
            HmiTemplateLayoutExecutionCheckTests.Run(Check);

            Console.WriteLine("== .s7res 的 en-US 扫描（原实现对每个真实文件都抛异常又被吞掉）==");
            RunS7ResScannerTests();

            Console.WriteLine("== 参数诊断 + 大响应寄存分页（坏了也悄无声息的两块）==");
            ExportsAndArgDiagnosticsTests.Run(Check);

            Console.WriteLine("== Unified JS 脚本的 SyntaxCheck 默认关闭 + 进程级致命错不许被吞（issue #36）==");
            UnifiedScriptSyntaxCheckTests.Run(Check, Skip);

            Console.WriteLine("== 画面分组里的画面不许隐形（PR #41）==");
            HmiScreenWalkTests.Run(Check);

            Console.WriteLine("== HMI 标签/画面元件的属性读取：缺属性不许拖垮整次调用，读不到的项不许消失 ==");
            HmiDetailReadTests.Run(Check);

            Console.WriteLine("== 反射桥：GetAttributes 批量读要放行，SetAttributes 仍要挡住 ==");
            ReflectionInvokeSafetyTests.Run(Check);

            Console.WriteLine("== DescribeBlockLogic 的 SCL 回读逐行还原：下标 / 调用 / 常量 / 引号（issue #42）==");
            SymbolQuotingReadbackTests.Run(Check);

            Console.WriteLine("== 工具安全表：annotations / Openness 串行闸 / CallTool 拒绝名单 ==");
            ToolSafetyTests.Run(Check, Skip);

            Console.WriteLine("== CallTool：异步工具要拿到结果本身，注入参数要被填上 ==");
            ToolBridgeTests.Run(Check);

            Console.WriteLine("== HTTP 传输：按 id 路由响应（超时不再连累后续请求）+ 安全判定 ==");
            HttpBridgeTests.Run(Check);

            Console.WriteLine("== 下载提示应答：只用手册里的枚举值，取消测试功能必须显式选择 ==");
            DownloadPromptPolicyTests.Run(Check);

            Console.WriteLine("== CLI 全局参数前置 / 连接失败带附加经过（#51）+ Unified 连接 IP 改写（#50）==");
            Issue50And51Tests.Run(Check);
            Issue54Tests.Run(Check);

            Console.WriteLine("== 2.7.9：交叉引用残缺不许报成功（#60）/ 导出被拒带结构化上下文（#63）/ HMI 变量表绝对地址 + 未知键报错（#57）==");
            Release279Tests.Run(Check, Skip);

            Console.WriteLine("== 2.7.10：交叉引用读子分支（#60）/ 列块含软件单元（#61）/ 软件单元类型与字段（#62）/ 绝对地址的 PLC 同步自检 ==");
            Release2710Tests.Run(Check, Skip);
            Console.WriteLine("== 2.7.11：交叉引用诊断节点（#60 补充）/ 服务端只读模式（#67）/ 按软件单元导出（#66）/ 软件单元变量表（#68）==");
            Release2711Tests.Run(Check, Skip);
            Console.WriteLine("== 2.7.12：S7CommPlus 按符号只读读值（#77）：选符号 / 值转换 / 总时限与卡死保护 ==");
            TiaMcpServer.Tests.S7PlusSymbolReadTests.Run(Check);
            TiaMcpServer.Tests.S7PlusSymbolReadTests.RunAudit1018(Check);
            TiaMcpServer.Tests.S7PlusHangTests.Run(Check);

            Console.WriteLine("== 日常编辑工具：参数校验 / 地址 / 组路径 / 归档文件名 / 整台设备守卫 ==");
            EverydayEditSpecTests.Run(Check);
            Console.WriteLine("== HMI language, events, property paths and tool search ==");
            PublicUxTests.Run(Check);

            Console.WriteLine("== DumpUnifiedHmiScreenBindings (PR #80): per-language text / failed & truncated diagnostics / paging ==");
            HmiBindingsDumpTests.Run(Check);

            Console.WriteLine("== plc-fence (opt-in): ImportBlocksFromDocuments stops before any block changes unless the fence says yes ==");
            PlcFenceTests.Run(Check, Skip);

            Console.WriteLine(_fail == 0
                ? $"{_pass} passed, {_fail} failed, {_skip} skipped."
                : $"{_pass} passed, {_fail} failed, {_skip} skipped.  <<< 有失败");
            return _fail == 0 ? 0 : 1;
        }

        /// <summary>
        /// .s7res 是 YAML，不是 XML。原实现拿 XML 解析器去读，对**每一个真实文件**都抛异常，
        /// 异常又被外面的 catch 吞掉 —— 于是「没有缺失的 en-US 条目」这个结论，
        /// 是在一次都没真正扫过的情况下得出的。这里用真实形态的行喂它。
        /// </summary>
        private static void RunS7ResScannerTests()
        {
            // 真实形态：MultiLingualTexts 容器 + 「- id: MLC_xxx」列表项 + 各语言行。
            var missing = new List<string>
            {
                "MultiLingualTexts:",
                "  - id: MLC_Comment",
                "    de-DE: 'Start'",
                "  - id: MLC_Title",
                "    en-US: 'Stop'",
            };
            var ids = TiaMcpServer.ModelContextProtocol.S7ResScanner.GetMissingEnUsIdsFromLines(missing);
            Check(ids.Contains("MLC_Comment"), "缺 en-US 的条目要被点名（MLC_Comment）");
            Check(!ids.Contains("MLC_Title"), "有 en-US 的条目不许被误报（MLC_Title）");

            // 反向哨兵：全都有 en-US 时必须一条都不报。
            // 少了这条，「永远返回空列表」的坏实现也能通过上面那两条里的第二条。
            var complete = new List<string>
            {
                "MultiLingualTexts:",
                "  - id: MLC_Comment",
                "    en-US: 'Start'",
                "  - id: MLC_Title",
                "    en-US: 'Stop'",
            };
            Check(TiaMcpServer.ModelContextProtocol.S7ResScanner.GetMissingEnUsIdsFromLines(complete).Count == 0,
                "[反向哨兵] 全都有 en-US 时不许报缺失");

            // [哨兵] 空输入不许崩：预检坏掉本身就该看得见，但不该把调用方一起带走。
            Check(TiaMcpServer.ModelContextProtocol.S7ResScanner.GetMissingEnUsIdsFromLines(new List<string>()).Count == 0,
                "[哨兵] 空输入返回空列表且不抛");
        }
    }
}
