using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TiaMcpServer.ModelContextProtocol;

namespace TiaMcpServer.Tests
{
    /// <summary>
    /// Offline cases for DeleteHmiTagTable (Classic WinCC HMI tag table delete, issue #81).
    ///
    /// The decisions that can silently go wrong in production live in the zero-dependency
    /// HmiTagTableDelete class and are fed synthetic names/files here:
    ///  - the requested name must be one literal name; a pattern, path or control character is
    ///    rejected, while ordinary names (CJK, spaces, dots, hyphens, parentheses) are accepted;
    ///  - the target is matched exactly and case-sensitively; a case-only difference is a
    ///    suggestion, never a reason to delete the other table;
    ///  - a backup is only usable when the file exists, is non-empty, parses as XML and names the
    ///    table that is about to be deleted;
    ///  - after Delete() the target must be gone and every other table that existed before must
    ///    still be listed; losing another table (or not being able to read back) is never success.
    /// </summary>
    internal static class DeleteHmiTagTableTests
    {
        public static void Run(Action<bool, string> check)
        {
            RunNameValidation(check);
            RunNameMatching(check);
            RunBackupFileCases(check);
            RunReadbackCases(check);
        }

        private static void RunNameValidation(Action<bool, string> check)
        {
            check(HmiTagTableDelete.ValidateRequestedName("测试表A") == null, "a CJK name is accepted");
            check(HmiTagTableDelete.ValidateRequestedName("Default tag table") == null, "a name with spaces is accepted");
            check(HmiTagTableDelete.ValidateRequestedName("Valves (1).v2-final") == null,
                "dots, hyphens, parentheses and a version suffix are ordinary name characters, not patterns");

            check(HmiTagTableDelete.ValidateRequestedName(null) != null, "null name is rejected");
            check(HmiTagTableDelete.ValidateRequestedName("") != null, "empty name is rejected");
            check(HmiTagTableDelete.ValidateRequestedName("   ") != null, "whitespace-only name is rejected");
            check(HmiTagTableDelete.ValidateRequestedName(" 测试表A") != null && HmiTagTableDelete.ValidateRequestedName("测试表A ") != null,
                "leading or trailing whitespace is rejected instead of silently trimmed");
            check(HmiTagTableDelete.ValidateRequestedName(new string('长', 257)) != null, "an over-long name is rejected");

            foreach (var bad in new[] { "*", "表*", "表?", "[A]", "a/b", "a\\b" })
            {
                var reason = HmiTagTableDelete.ValidateRequestedName(bad);
                check(reason != null, $"wildcard/path character in '{bad}' is rejected");
            }
            check(HmiTagTableDelete.ValidateRequestedName("表*")?.Contains("*") == true, "the rejection names the offending character");
            check(HmiTagTableDelete.ValidateRequestedName("表\tA") != null || HmiTagTableDelete.ValidateRequestedName("表\u0001A") != null,
                "a control character is rejected");
            check(HmiTagTableDelete.ValidateRequestedName("表\u0001A") != null, "a control character (U+0001) is rejected");
        }

        private static void RunNameMatching(Action<bool, string> check)
        {
            var names = new[] { "默认变量表", "测试表A", "TestTable", "测试表B" };

            check(HmiTagTableDelete.FindExactName(names, "测试表A") == "测试表A", "an exact name is found");
            check(HmiTagTableDelete.FindExactName(names, "TestTable") == "TestTable", "an exact ASCII name is found");
            check(HmiTagTableDelete.FindExactName(names, "测试表a") == null, "a case-only difference is NOT a match");
            check(HmiTagTableDelete.FindExactName(names, "testtable") == null, "a case-only ASCII difference is NOT a match");
            check(HmiTagTableDelete.FindExactName(names, "测试表") == null, "a partial name is NOT a match");
            check(HmiTagTableDelete.FindExactName(names, "测试表A ") == null, "a name with a trailing space is NOT a match");

            var lookalikes = HmiTagTableDelete.CaseInsensitiveLookalikes(names, "testtable");
            check(lookalikes.Count == 1 && lookalikes[0] == "TestTable", "a case-only lookalike is offered as a suggestion");
            check(HmiTagTableDelete.CaseInsensitiveLookalikes(names, "测试表C").Count == 0, "no lookalike when no name differs only by case");

            var fileName = HmiTagTableDelete.BuildBackupFileName("测试表A", new DateTime(2027, 1, 1, 16, 58, 3, 21));
            check(fileName.StartsWith("HmiTagTable_测试表A_", StringComparison.Ordinal) && fileName.EndsWith(".xml", StringComparison.Ordinal),
                "backup file name carries the table name and .xml (actual: " + fileName + ")");
            check(fileName.Contains("20270101_165803_021"), "backup file name carries the timestamp");
            var badName = HmiTagTableDelete.BuildBackupFileName("a<b>c:d|e?f*g\"h/i\\j", new DateTime(2027, 1, 1));
            check(badName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 || badName.EndsWith(".xml", StringComparison.Ordinal),
                "separators inside a table name cannot escape the backup directory (actual: " + badName + ")");
            check(badName.IndexOfAny(new[] { '<', '>', ':', '|', '?', '*', '"', '/', '\\' }) < 0 && badName.EndsWith(".xml", StringComparison.Ordinal),
                "Windows-invalid file name characters are replaced on every platform, not only on Windows (actual: " + badName + ")");
            check(Path.GetFileName(badName) == badName, "the produced backup name is a single file name, never a path");
        }

        private static void RunBackupFileCases(Action<bool, string> check)
        {
            var tmp = Path.Combine(Path.GetTempPath(), "hmi-tagtable-delete-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                const string target = "测试表A";
                var good = Path.Combine(tmp, "good.xml");
                // Same shape TIA V20 exports for a Classic HMI tag table.
                File.WriteAllText(good,
                    "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<Document>\r\n  <Engineering version=\"V20\" />\r\n"
                    + "  <Hmi.Tag.TagTable ID=\"0\">\r\n    <AttributeList>\r\n      <Name>测试表A</Name>\r\n    </AttributeList>\r\n  </Hmi.Tag.TagTable>\r\n</Document>");

                long bytes;
                var problem = HmiTagTableDelete.ValidateBackupFile(good, target, out bytes);
                check(problem == null && bytes > 0, "[sentinel] a valid exported backup naming the target is accepted (problem: " + (problem ?? "none") + ")");

                var missing = Path.Combine(tmp, "does-not-exist.xml");
                problem = HmiTagTableDelete.ValidateBackupFile(missing, target, out bytes);
                check(problem != null && problem.Contains("does not exist") && bytes == 0, "a missing backup file is rejected");

                var empty = Path.Combine(tmp, "empty.xml");
                File.WriteAllText(empty, "");
                problem = HmiTagTableDelete.ValidateBackupFile(empty, target, out bytes);
                check(problem != null && problem.Contains("empty") && bytes == 0, "an empty backup file is rejected");

                var notXml = Path.Combine(tmp, "notxml.xml");
                File.WriteAllText(notXml, "this is not xml <<<");
                problem = HmiTagTableDelete.ValidateBackupFile(notXml, target, out bytes);
                check(problem != null && problem.Contains("not valid XML"), "a non-XML backup file is rejected");

                var noTable = Path.Combine(tmp, "other.xml");
                File.WriteAllText(noTable, "<Document><Engineering version=\"V20\" /></Document>");
                problem = HmiTagTableDelete.ValidateBackupFile(noTable, target, out bytes);
                check(problem != null && problem.Contains("does not contain"), "an XML file without a tag table element is rejected");

                var wrong = Path.Combine(tmp, "wrong.xml");
                File.WriteAllText(wrong, File.ReadAllText(good).Replace("<Name>测试表A</Name>", "<Name>测试表B</Name>"));
                problem = HmiTagTableDelete.ValidateBackupFile(wrong, target, out bytes);
                check(problem != null && problem.Contains("测试表B") && problem.Contains("测试表A"),
                    "a backup that names a different table is rejected (actual: " + (problem ?? "null") + ")");

                var caseWrong = Path.Combine(tmp, "case.xml");
                File.WriteAllText(caseWrong, File.ReadAllText(good).Replace("<Name>测试表A</Name>", "<Name>testtable</Name>"));
                problem = HmiTagTableDelete.ValidateBackupFile(caseWrong, "TestTable", out bytes);
                check(problem != null, "a backup whose table name differs only by case is rejected for an exact-name delete");

                problem = HmiTagTableDelete.ValidateBackupFile(null, target, out bytes);
                check(problem != null, "a missing backup path is rejected");
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }

        private static void RunReadbackCases(Action<bool, string> check)
        {
            var before = new[] { "默认变量表", "测试表A", "测试表B", "测试表C" };

            var ok = HmiTagTableDelete.VerifyAfterDelete(before, new[] { "默认变量表", "测试表B", "测试表C" }, "测试表A");
            check(ok.Ok && ok.TargetAbsent && ok.AllOtherTablesKept && ok.MissingOthers.Count == 0,
                "[sentinel] target gone and every other table kept -> verified");
            check(!ok.MissingOthers.Contains("测试表A"), "the deleted target is not counted as a missing sibling");

            var stillThere = HmiTagTableDelete.VerifyAfterDelete(before, before.ToArray(), "测试表A");
            check(!stillThere.Ok && !stillThere.TargetAbsent && stillThere.AllOtherTablesKept,
                "Delete() reported done but the target is still listed -> NOT verified (TargetAbsent=false)");

            var lostSibling = HmiTagTableDelete.VerifyAfterDelete(before, new[] { "默认变量表", "测试表B" }, "测试表A");
            check(!lostSibling.Ok && lostSibling.TargetAbsent && !lostSibling.AllOtherTablesKept
                && lostSibling.MissingOthers.Count == 1 && lostSibling.MissingOthers[0] == "测试表C",
                "target gone but another table disappeared too -> NOT verified, the missing sibling is named");

            var emptyAfter = HmiTagTableDelete.VerifyAfterDelete(before, new string[0], "测试表A");
            check(!emptyAfter.Ok && emptyAfter.TargetAbsent && !emptyAfter.AllOtherTablesKept && emptyAfter.MissingOthers.Count == 3,
                "an unreadable/empty read-back cannot pass as success because the sibling tables are missing");

            var onlyTargetBefore = new[] { "测试表A" };
            var only = HmiTagTableDelete.VerifyAfterDelete(onlyTargetBefore, new string[0], "测试表A");
            check(only.Ok, "deleting the only table leaves an empty list, which is verified");

            var extraAfter = HmiTagTableDelete.VerifyAfterDelete(before, new[] { "默认变量表", "测试表B", "测试表C", "新增表D" }, "测试表A");
            check(extraAfter.Ok, "an unrelated table added meanwhile does not fail verification");
        }
    }
}
