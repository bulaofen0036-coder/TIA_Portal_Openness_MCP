using System;
using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace TiaMcpServer.ModelContextProtocol
{
    public static partial class McpServer
    {
        [McpServerTool(Name = "DumpUnifiedHmiScreenBindings"), Description("[L2][HMI-Unified][READ-ONLY] Dump every Unified HMI screen item with its text, scalar properties, InputBehavior, Dynamizations (including TagDynamization tag names), EventHandlers (including ScriptCode), PropertyEventHandlers and PressedStateTags. Solves the gap where GetHmiScreenItemDetails only returns simple attributes and GetObjectProperty cannot enumerate nested dynamization/event objects. Use itemTypes to filter (e.g. 'HmiButton,HmiIOField,HmiToggleSwitch,HmiSymbolicIOField'), offset/limit to page, or outputPath to write the complete JSON to a local file. Requires Connect/AttachToOpenProject.")]
        public static ResponseMessage DumpUnifiedHmiScreenBindings(
            [Description("hmiSoftwarePath: HMI software path, e.g. 'HMI_RT_2'")] string hmiSoftwarePath,
            [Description("screenName: target Unified screen name, e.g. 'Main'")] string screenName,
            [Description("itemTypes: optional comma-separated short or full type names; e.g. 'HmiButton,HmiIOField,HmiToggleSwitch,HmiSymbolicIOField'; empty means all items")] string itemTypes = "",
            [Description("offset: zero-based start index in the filtered item list; default 0")] int offset = 0,
            [Description("limit: maximum items to return; 0 means all remaining")] int limit = 0,
            [Description("outputPath: optional local JSON file path. When set, the full result is written there and the response contains only a summary")] string outputPath = "")
        {
            try
            {
                return Portal.DumpUnifiedHmiScreenBindings(hmiSoftwarePath, screenName, itemTypes, offset, limit, outputPath);
            }
            catch (Exception ex) when (!(ex is McpException))
            {
                throw new McpException($"Unexpected error dumping HMI bindings for screen '{screenName}': {ex.Message}", ex, McpErrorCode.InternalError);
            }
        }
    }
}
