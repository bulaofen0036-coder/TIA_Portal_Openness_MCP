using Siemens.Engineering.Hmi;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using TiaMcpServer.ModelContextProtocol;

namespace TiaMcpServer.Siemens
{
    // Partial: Classic WinCC (HmiTarget) tag table deletion — DeleteHmiTagTable.
    //
    // Guard rails, in order (each one can stop the operation before anything changes):
    //  1. the name must be ONE literal name (validated in the zero-dependency HmiTagTableDelete class)
    //     and must match a listed table exactly and case-sensitively;
    //  2. dryRun=true (the default) only reports the table, its tags and whether it is a system object;
    //  3. before Delete() the original table is exported to a backup file, and that file is parsed
    //     to prove it really names the table about to be deleted. Any backup problem aborts;
    //  4. Delete() is invoked once; a throwing Delete() is reported with the backup path;
    //  5. afterwards the tag tables are listed again: the target must be gone and every other table
    //     that existed before must still be there. Anything else is reported as failure;
    //  6. the project is never saved here. The caller reviews the result and calls SaveProject.
    public partial class Portal
    {
        /// <summary>
        /// Preview or delete ONE Classic WinCC HMI tag table (HmiTarget), by exact name.
        /// Returns the structured report; the MCP layer wraps it into ResponseJsonReport.
        /// </summary>
        public JsonObject DeleteHmiTagTable(string hmiSoftwarePath, string tagTableName, bool dryRun = true, string backupDirectory = "")
        {
            // ---- 1. parameters (validated before any connection-dependent work) ----
            if (string.IsNullOrWhiteSpace(hmiSoftwarePath))
            {
                throw new PortalException(PortalErrorCode.InvalidParams,
                    "DeleteHmiTagTable: hmiSoftwarePath is empty. Pass the Classic HMI software path, e.g. 'HMI_RT_1'.");
            }
            var nameError = HmiTagTableDelete.ValidateRequestedName(tagTableName);
            if (nameError != null)
            {
                throw new PortalException(PortalErrorCode.InvalidParams, "DeleteHmiTagTable: " + nameError);
            }

            if (IsProjectNull())
            {
                throw new PortalException(PortalErrorCode.InvalidState,
                    "DeleteHmiTagTable: no project is open. Connect / AttachToOpenProject first.");
            }

            var sw = GetSoftwareContainer(hmiSoftwarePath)?.Software;
            if (sw == null)
            {
                throw new PortalException(PortalErrorCode.NotFound,
                    $"DeleteHmiTagTable: HMI software not found at '{hmiSoftwarePath}'. Resolve the exact path with GetProjectTree / GetHmiProgramInfo.");
            }

            bool classic = sw is HmiTarget || string.Equals(sw.GetType().Name, "HmiTarget", StringComparison.Ordinal);
            if (!classic)
            {
                throw new PortalException(PortalErrorCode.InvalidParams,
                    $"DeleteHmiTagTable supports Classic WinCC HMI (HmiTarget) only. '{hmiSoftwarePath}' is {sw.GetType().FullName ?? sw.GetType().Name}. Unified HMI tag tables are not handled by this tool.");
            }

            // ---- 2. resolve the table by exact name from the live list ----
            var before = ListHmiTagTableNames(sw, out var listError);
            if (listError != null)
            {
                throw new PortalException(PortalErrorCode.OpennessError,
                    $"DeleteHmiTagTable: could not enumerate the tag tables of '{hmiSoftwarePath}': {listError}. Nothing was changed.");
            }

            var exact = HmiTagTableDelete.FindExactName(before, tagTableName);
            if (exact == null)
            {
                var lookalikes = HmiTagTableDelete.CaseInsensitiveLookalikes(before, tagTableName);
                throw new PortalException(PortalErrorCode.NotFound,
                    $"DeleteHmiTagTable: no Classic HMI tag table is named exactly '{tagTableName}' in '{hmiSoftwarePath}'."
                    + (lookalikes.Count > 0 ? " Names that differ only by letter case (not deleted): " + string.Join(", ", lookalikes) + "." : "")
                    + (before.Count > 0 ? " Available: " + string.Join(", ", before) : " (this HMI has no tag tables)"),
                    before);
            }

            var tables = ListHmiTagTableObjects(sw);
            object? table = null;
            for (int i = 0; i < before.Count && i < tables.Count; i++)
            {
                if (string.Equals(before[i], exact, StringComparison.Ordinal)) { table = tables[i]; break; }
            }
            if (table == null)
            {
                throw new PortalException(PortalErrorCode.OpennessError,
                    $"DeleteHmiTagTable: '{exact}' was listed but its object could not be resolved. Nothing was changed.");
            }

            // ---- 3. inspect the target (read-only) ----
            bool? isSystemObject = TryGetPropertyValue(table, "IsSystemObject") as bool?;
            if (isSystemObject == true)
            {
                throw new PortalException(PortalErrorCode.InvalidParams,
                    $"DeleteHmiTagTable: '{exact}' is a system object (IsSystemObject=true) and is refused. Nothing was changed.");
            }

            var tagNames = new List<string>();
            string? tagReadError = null;
            var tagCollection = TryGetPropertyValue(table, "Tags");
            if (tagCollection is IEnumerable tagsEnum)
            {
                try
                {
                    foreach (var tag in tagsEnum)
                    {
                        if (tag == null) continue;
                        tagNames.Add(TryGetPropertyValue(tag, "Name")?.ToString() ?? "");
                    }
                }
                catch (Exception ex)
                {
                    tagReadError = UnwrapException(ex).Message;
                }
            }

            var warnings = new JsonArray();
            warnings.Add("删除后这张表里的 HMI 变量会一并消失；引用这些变量的画面、面板或脚本在运行期可能断链，请在 TIA 里先确认没有画面依赖它。");
            if (tagReadError != null)
            {
                warnings.Add("读取标签列表不完整：" + tagReadError + "。tagCount/tags 可能偏少，但这不影响删除本身的判定。");
            }

            var data = new JsonObject
            {
                ["hmiSoftwarePath"] = hmiSoftwarePath,
                ["hmiSoftwareKind"] = "Classic",
                ["requestedTagTableName"] = tagTableName,
                ["resolvedTagTableName"] = exact,
                ["isSystemObject"] = isSystemObject.HasValue ? JsonValue.Create(isSystemObject.Value) : null,
                ["tagCount"] = tagNames.Count,
                ["tags"] = new JsonArray(tagNames.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray()),
                ["tagListComplete"] = tagReadError == null,
                ["dryRun"] = dryRun,
                ["deleted"] = false,
                ["verifiedAbsent"] = false,
                ["saved"] = false,
                ["warnings"] = warnings
            };

            if (dryRun)
            {
                return data;
            }

            // ---- 4. backup BEFORE anything is deleted ----
            string backupDir;
            try
            {
                backupDir = string.IsNullOrWhiteSpace(backupDirectory)
                    ? Path.Combine(Path.GetTempPath(), "TiaMcpServer_HmiTagTableBackups")
                    : Path.GetFullPath(backupDirectory);
                Directory.CreateDirectory(backupDir);
            }
            catch (Exception ex)
            {
                throw new PortalException(PortalErrorCode.InvalidParams,
                    $"DeleteHmiTagTable: backup directory cannot be created ({ex.Message}). Nothing was deleted; '{exact}' is unchanged.");
            }

            var backupPath = Path.Combine(backupDir, HmiTagTableDelete.BuildBackupFileName(exact, DateTime.Now));
            if (File.Exists(backupPath))
            {
                backupPath = Path.Combine(backupDir,
                    HmiTagTableDelete.BuildBackupFileName(exact + "_" + Guid.NewGuid().ToString("N").Substring(0, 8), DateTime.Now));
            }

            string? exportError = null;
            bool exported;
            try
            {
                exported = TryExportEngineeringObject(table, backupPath, out exportError);
            }
            catch (Exception ex)
            {
                exported = false;
                exportError = UnwrapException(ex).Message;
            }

            string? backupProblem;
            if (!exported)
            {
                backupProblem = "export failed: " + (exportError ?? "unknown error");
            }
            else
            {
                backupProblem = HmiTagTableDelete.ValidateBackupFile(backupPath, exact, out _);
                if (backupProblem != null && File.Exists(backupPath))
                {
                    try { File.Delete(backupPath); } catch { /* a stray incomplete backup is not worth failing over */ }
                }
            }
            if (!exported || backupProblem != null)
            {
                throw new PortalException(PortalErrorCode.ExportFailed,
                    $"DeleteHmiTagTable: backup of '{exact}' could not be verified ({backupProblem ?? "export failed"}). NOTHING was deleted; the table is unchanged. The project was not saved.");
            }

            long backupBytes;
            HmiTagTableDelete.ValidateBackupFile(backupPath, exact, out backupBytes);
            data["backupPath"] = backupPath;
            data["backupBytes"] = backupBytes;
            data["backupVerified"] = true;

            // ---- 5. delete once ----
            var deleteMethod = table.GetType().GetMethod("Delete", Type.EmptyTypes);
            if (deleteMethod == null)
            {
                throw new PortalException(PortalErrorCode.OpennessError,
                    $"DeleteHmiTagTable: '{exact}' ({table.GetType().FullName}) has no callable Delete(). Nothing was deleted. Backup is at '{backupPath}'.");
            }
            try
            {
                deleteMethod.Invoke(table, null);
            }
            catch (Exception ex)
            {
                var inner = UnwrapException(ex);
                throw new PortalException(PortalErrorCode.OpennessError,
                    $"DeleteHmiTagTable: Delete() failed for '{exact}': {inner.GetType().Name}: {inner.Message}. "
                    + $"The table may still exist; backup is at '{backupPath}'. The project was NOT saved. Check the table in TIA before continuing.",
                    null, inner);
            }
            data["deleted"] = true;

            // ---- 6. read back from a freshly enumerated tag table list ----
            var swAfter = GetSoftwareContainer(hmiSoftwarePath)?.Software;
            List<string> after;
            string? afterError = null;
            if (swAfter == null)
            {
                after = new List<string>();
                afterError = "HMI software could not be resolved again after Delete().";
            }
            else
            {
                after = ListHmiTagTableNames(swAfter, out afterError);
            }

            HmiTagTableDeleteVerdict verdict;
            if (afterError != null)
            {
                verdict = new HmiTagTableDeleteVerdict { TargetAbsent = false, AllOtherTablesKept = false };
                data["readbackError"] = afterError;
                data["verifiedAbsent"] = false;
            }
            else
            {
                verdict = HmiTagTableDelete.VerifyAfterDelete(before, after, exact);
                data["verifiedAbsent"] = verdict.TargetAbsent;
            }
            data["remainingTagTables"] = new JsonArray(after.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
            data["otherTablesKept"] = verdict.AllOtherTablesKept;
            if (verdict.MissingOthers.Count > 0)
            {
                data["missingOtherTables"] = new JsonArray(verdict.MissingOthers.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
            }
            data["verified"] = verdict.Ok;

            return data;
        }

        private static List<object> ListHmiTagTableObjects(object sw)
        {
            var list = new List<object>();
            try
            {
                var collection = TryGetHmiTagTablesCollection(sw);
                if (collection is IEnumerable en)
                {
                    foreach (var t in en)
                        if (t != null) list.Add(t);
                }
            }
            catch
            {
                // ListHmiTagTableNames reports the same problem through listError.
            }
            return list;
        }

        private static List<string> ListHmiTagTableNames(object sw, out string? error)
        {
            error = null;
            var names = new List<string>();
            try
            {
                var collection = TryGetHmiTagTablesCollection(sw);
                if (collection == null)
                {
                    error = "TagTables collection not found on " + (sw.GetType().FullName ?? sw.GetType().Name);
                    return names;
                }
                foreach (var t in (IEnumerable)collection)
                {
                    if (t == null) continue;
                    names.Add(TryGetPropertyValue(t, "Name")?.ToString() ?? "");
                }
            }
            catch (Exception ex)
            {
                error = UnwrapException(ex).GetType().Name + ": " + UnwrapException(ex).Message;
            }
            return names;
        }

        private static Exception UnwrapException(Exception ex)
        {
            var e = ex;
            while (e is TargetInvocationException tie && tie.InnerException != null) e = tie.InnerException;
            return e;
        }
    }
}
