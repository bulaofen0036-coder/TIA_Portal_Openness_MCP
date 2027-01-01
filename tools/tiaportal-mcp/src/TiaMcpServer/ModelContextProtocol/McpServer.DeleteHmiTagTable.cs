using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using TiaMcpServer.Siemens;

namespace TiaMcpServer.ModelContextProtocol
{
    public static partial class McpServer
    {
        [McpServerTool(Name = "DeleteHmiTagTable"), Description(
            "[L2][HMI-Classic][Destructive] Preview or delete ONE Classic WinCC HMI (HmiTarget, e.g. HMI_RT_1) tag table by exact name. "
            + "Defaults to dryRun=true: only reports the table, its HMI tags and whether it is a system object - nothing is changed. "
            + "Pass dryRun=false explicitly to delete. Before Delete() the original table is exported to a backup file, the backup is parsed to prove it really names the target, "
            + "and the backup path is returned; if the backup fails NOTHING is deleted. After Delete() the tag tables are listed again: the target must be gone and every other table "
            + "must still be there, otherwise the call fails. The project is NOT saved automatically - review the result and call SaveProject yourself. "
            + "Unified HMI and system objects (IsSystemObject=true) are refused. The name is matched literally and case-sensitively; wildcards and path separators are rejected. "
            + "Use GetHmiTagTables to get exact names; the backup XML can be re-imported with ImportHmiTagTable.")]
        public static ResponseJsonReport DeleteHmiTagTable(
            [Description("hmiSoftwarePath: Classic WinCC HMI software path, e.g. 'HMI_RT_1' (HmiTarget)")] string hmiSoftwarePath,
            [Description("tagTableName: exact name of ONE Classic HMI tag table as listed by GetHmiTagTables; matched literally and case-sensitively; wildcards and path separators are rejected")] string tagTableName,
            [Description("dryRun: DEFAULT true - only previews the table, deletes nothing. Pass false explicitly to export a backup and delete")] bool dryRun = true,
            [Description("backupDirectory: optional folder for the pre-delete XML backup; empty uses %TEMP%\\TiaMcpServer_HmiTagTableBackups")] string backupDirectory = "")
        {
            try
            {
                var data = Portal.DeleteHmiTagTable(hmiSoftwarePath, tagTableName, dryRun, backupDirectory);

                bool isDryRun = data["dryRun"]?.GetValue<bool>() ?? dryRun;
                bool deleted = data["deleted"]?.GetValue<bool>() ?? false;
                bool verifiedAbsent = data["verifiedAbsent"]?.GetValue<bool>() ?? false;
                bool otherTablesKept = data["otherTablesKept"]?.GetValue<bool>() ?? true;
                bool verified = data["verified"]?.GetValue<bool>() ?? false;
                string resolved = data["resolvedTagTableName"]?.GetValue<string>() ?? tagTableName;
                int tagCount = data["tagCount"]?.GetValue<int>() ?? 0;
                string? backupPath = data["backupPath"]?.GetValue<string>();
                // backupBytes comes from a FileInfo length (long). Reading it with GetValue<int>()
                // throws "Int64 cannot be converted to Int32" AFTER the delete already happened,
                // which would turn a completed deletion into a tool error. Read it as long.
                long backupBytes = 0;
                if (data["backupBytes"] is JsonValue backupBytesNode)
                {
                    if (backupBytesNode.TryGetValue<long>(out var asLong)) backupBytes = asLong;
                    else if (backupBytesNode.TryGetValue<int>(out var asInt)) backupBytes = asInt;
                }

                var warnings = new List<string>();
                if (data["warnings"] is JsonArray raw)
                    warnings.AddRange(raw.Select(w => w?.GetValue<string>()).Where(w => w != null)!);

                bool ok;
                string message;
                var errors = new List<string>();
                JsonArray nextActions;

                if (isDryRun)
                {
                    ok = true;
                    message = $"[dryRun] Nothing was changed. Classic HMI tag table '{resolved}' in '{hmiSoftwarePath}' has {tagCount} tag(s). "
                            + "Review data.tags. Call DeleteHmiTagTable again with dryRun=false to export a backup and delete it; the project is never saved automatically.";
                    nextActions = new JsonArray
                    {
                        "确认 tagCount/tags 无误，且没有画面或脚本依赖这些变量",
                        "再次调用 DeleteHmiTagTable(dryRun=false) —— 会先导出并校验备份，再删除并回读核对",
                    };
                }
                else if (deleted && verifiedAbsent && otherTablesKept && verified)
                {
                    ok = true;
                    message = $"Deleted Classic HMI tag table '{resolved}' ({tagCount} tag(s)) from '{hmiSoftwarePath}'. "
                            + $"Backup: '{backupPath}' ({backupBytes} bytes). Read-back confirmed the table is gone and all other tag tables are still present. "
                            + "The project was NOT saved: review, then call SaveProject to keep the deletion.";
                    nextActions = new JsonArray
                    {
                        "检查 backupPath 备份文件（可再用 ImportHmiTagTable 恢复）",
                        "SaveProject —— 确认无误后再保存（本工具不自动保存）",
                    };
                }
                else
                {
                    ok = false;
                    if (!deleted)
                        errors.Add($"Delete() was not completed for '{resolved}'.");
                    if (!verifiedAbsent)
                    {
                        var readbackError = data["readbackError"]?.GetValue<string>();
                        errors.Add(readbackError ?? $"Read-back still lists '{resolved}' after Delete() (or the tag tables could not be re-read).");
                    }
                    if (deleted && verifiedAbsent && !otherTablesKept)
                    {
                        var missing = data["missingOtherTables"] is JsonArray m
                            ? string.Join(", ", m.Select(x => x?.GetValue<string>() ?? ""))
                            : "";
                        errors.Add("Read-back: other tag table(s) that existed before are missing afterwards: " + missing);
                    }
                    if (!errors.Any())
                        errors.Add($"Deletion of '{resolved}' could not be verified (deleted={deleted}, verifiedAbsent={verifiedAbsent}, otherTablesKept={otherTablesKept}).");

                    message = $"DeleteHmiTagTable: deletion of '{resolved}' could NOT be verified. " + string.Join(" ", errors)
                            + (backupPath != null ? $" Backup is at '{backupPath}'." : " A backup was requested before Delete(); see data.backupPath if present.")
                            + " Do NOT continue as if the table were deleted; check it in TIA first. The project was NOT saved.";
                    warnings.Add("回读核对没有通过，本次结果不可信；请以 data.remainingTagTables 和 TIA 实际列表为准。");
                    nextActions = new JsonArray
                    {
                        "不要在未核对的情况下继续修改或 SaveProject",
                        "在 TIA 中确认该标签表是否还在；必要时用 backupPath 通过 ImportHmiTagTable 恢复",
                    };
                }

                return new ResponseJsonReport
                {
                    Ok = ok,
                    Message = message,
                    Data = data,
                    Warnings = warnings.Count > 0 ? warnings.ToArray() : null,
                    Errors = errors.Count > 0 ? errors.ToArray() : null,
                    OutputPath = backupPath,
                    Meta = new JsonObject
                    {
                        ["timestamp"] = DateTime.Now,
                        ["tool"] = "DeleteHmiTagTable",
                        ["success"] = ok,
                        ["dryRun"] = isDryRun,
                        ["deleted"] = deleted,
                        ["verifiedAbsent"] = verifiedAbsent,
                        ["verified"] = verified,
                        ["saved"] = false,
                        ["backupPath"] = backupPath != null ? JsonValue.Create(backupPath) : null,
                        ["nextActions"] = nextActions,
                    }
                };
            }
            catch (PortalException pex)
            {
                var code = pex.Code == PortalErrorCode.InvalidParams ? McpErrorCode.InvalidParams : McpErrorCode.InternalError;
                throw new McpException(
                    $"DeleteHmiTagTable '{tagTableName}' failed [{pex.Code}]: {pex.Message}",
                    pex, code);
            }
            catch (Exception ex) when (ex is not McpException)
            {
                throw new McpException(
                    $"Unexpected error deleting Classic HMI tag table '{tagTableName}': {ex.Message}{McpHints.Recovery(ex)}",
                    ex, McpErrorCode.InternalError);
            }
        }
    }
}
