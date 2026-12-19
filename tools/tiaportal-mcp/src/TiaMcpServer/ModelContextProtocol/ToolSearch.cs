using System;
using System.Linq;

namespace TiaMcpServer.ModelContextProtocol
{
    // Translate domain terms once per query. Unknown words keep the original substring search.
    internal sealed class ToolSearch
    {
        private static readonly (string Word, string Keywords)[] Aliases =
        {
            ("交叉引用", "cross reference"), ("变量表", "tag table"), ("符号表", "tag table"),
            ("监控表", "watch table"), ("监视表", "watch table"), ("监视与强制表", "watch table"),
            ("优化数据块", "optimized db"), ("优化", "optimized"), ("数据块", "db"),
            ("按钮", "button"), ("按下", "down"), ("松开", "up"), ("事件", "event"),
            ("脚本", "script"), ("报警", "alarm"), ("画面", "screen"), ("硬件", "hardware"),
            ("程序块", "block"), ("工程", "project"), ("项目", "project"),
            ("编译", "compile"), ("诊断", "diagnose"), ("读取", "read"), ("查看", "get"),
            ("查询", "get"), ("创建", "create"), ("新建", "create"), ("删除", "delete"),
            ("导出", "export"), ("导入", "import"), ("写入", "write"), ("修改", "set")
        };

        private readonly string[] terms;
        private readonly string? action;
        private readonly bool optimizedDb;

        public ToolSearch(string? query)
        {
            var text = (query ?? "").ToLowerInvariant();
            foreach (var pair in Aliases) text = text.Replace(pair.Word, " " + pair.Keywords + " ");
            terms = text.Split(new[] { ' ', ',', ';', '\t', '\r', '\n', '，', '；' }, StringSplitOptions.RemoveEmptyEntries)
                .Distinct().ToArray();
            action = terms.FirstOrDefault(t => t == "create" || t == "delete" || t == "export" ||
                t == "import" || t == "write" || t == "set" || t == "read" || t == "get");
            optimizedDb = terms.Contains("optimized") && terms.Contains("db");
        }

        public int Score(string name, string description)
        {
            if (terms.Length == 0) return 1;
            string n = name.ToLowerInvariant(), d = description.ToLowerInvariant();
            int score = 0;
            foreach (var term in terms)
            {
                if (n == term) return int.MaxValue;
                if (n.Contains(term)) score += 20;
                if (d.Contains(term)) score += 3;
            }
            if (score == 0) return 0;
            // Prefer inspection for bare object names. Explicit actions take priority.
            if (action != null && n.StartsWith(action, StringComparison.Ordinal)) score += 14;
            else if ((action == null || action == "get" || action == "read") &&
                (n.StartsWith("get", StringComparison.Ordinal) || n.StartsWith("describe", StringComparison.Ordinal) ||
                 n.StartsWith("read", StringComparison.Ordinal))) score += 5;

            if (optimizedDb && (action == null || action == "read" || action == "get") &&
                name == "ReadPlcSymbolsS7Plus") score += 45;
            if (name == "GetPlcTagTables" && terms.Contains("tag") && terms.Contains("table") &&
                !terms.Contains("hmi") && (action == null || action == "read" || action == "get")) score += 6;
            if (terms.Contains("compile") && name == "CompileSoftware") score += 10;
            return score;
        }
    }
}
