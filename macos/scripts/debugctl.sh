#!/usr/bin/env bash
# 送指令給 DEBUG 建置的測試版(見 Sources/MCPHubCore/DebugControl.swift)。
#
#   scripts/debugctl.sh <通道> <指令> [參數…]
#
# 通道就是啟動測試版時的 MCPHUB_DEBUG_CHANNEL。走 distributed notification,
# 不碰鍵盤、滑鼠,也不會把測試版叫到前面。
set -euo pipefail
[ $# -ge 2 ] || { echo "用法:$0 <通道> <指令> [參數…]" >&2; exit 2; }
exec osascript -l JavaScript -e '
ObjC.import("Foundation");
function run(argv) {
    $.NSDistributedNotificationCenter.defaultCenter
        .postNotificationNameObjectUserInfoDeliverImmediately(
            "MCPHub.debug." + argv[0], argv.slice(1).join("\u001f"), $(), true);
}' "$@"
