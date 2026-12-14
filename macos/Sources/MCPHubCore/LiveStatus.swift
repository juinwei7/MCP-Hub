import Foundation

/// 後端推過來的即時事件(`GET /events`,SSE)。
///
/// 輪詢 10 秒一次,對「按下新增之後幾秒就連好」太慢:那一列會一直寫著「連線中…」,
/// 明明早就連好了。所以下游狀態一變後端就推一個 `server_status`,app 收到就重新整理。
struct HubEvent: Sendable, Equatable {
    let name: String
    /// 事件的 JSON 內容,要用時再解成具體型別
    let data: Data
}

/// `server_status` 的內容。reason 說是為什麼連的,app 靠它分辨「這是我剛按的」還是
/// 背景健康檢查 —— 決定要不要給提示、要不要跳異常通知。
struct ServerStatusEvent: Decodable, Equatable {
    let slug: String
    let name: String
    let status: String
    let detail: String
    let reason: String
    let toolCount: Int

    enum CodingKeys: String, CodingKey {
        case slug, name, status, detail, reason
        case toolCount = "tool_count"
    }

    /// 使用者自己按的(新增、編輯、檢查、重抓、全部檢查、打開開關、授權),不是背景健康檢查
    var isUserInitiated: Bool { reason != "health" }

    /// 做完時給的短提示。只有新增、編輯、授權這三種「換了設定、想知道成不成」的才給;
    /// 檢查、重抓的結果就是那一列本身,不另外說。失敗不給提示 —— 原因留在列上。
    var toastText: String? {
        guard status == "ok" else { return nil }
        let tools = toolCount > 0 ? "抓到 \(toolCount) 個工具" : "但它沒有提供任何工具"
        switch reason {
        case "added": return "已新增「\(name)」,\(tools)"
        case "updated": return "已更新「\(name)」,\(tools)"
        case "oauth": return "「\(name)」授權完成,\(tools)"
        default: return nil
        }
    }
}

/// 把 SSE 的一行一行組成事件。
///
/// `URLSession.AsyncBytes.lines` 會把空行吃掉,所以不能照規格「空行代表一個事件結束」。
/// 後端每個事件剛好是一行 `event:` 接一行 `data:`(`api._sse`),收到 `data:` 就送出。
struct SSEParser {
    private var name = "message"

    mutating func feed(_ line: String) -> HubEvent? {
        if line.isEmpty {
            name = "message"
            return nil
        }
        if line.hasPrefix("event:") {
            name = line.dropFirst("event:".count).trimmingCharacters(in: .whitespaces)
            return nil
        }
        if line.hasPrefix("data:") {
            let payload = line.dropFirst("data:".count).trimmingCharacters(in: .whitespaces)
            defer { name = "message" }
            return HubEvent(name: name, data: Data(payload.utf8))
        }
        return nil   // 註解(:開頭)、id、retry 都用不到
    }
}

extension HubClient {
    /// 開一條 `/events` 連線,一直讀到斷線為止。斷線由呼叫端決定要不要重連。
    func events() -> AsyncThrowingStream<HubEvent, Error> {
        let url = URL(string: "http://127.0.0.1:\(port)/api/v1/events")!
        let token = token
        return AsyncThrowingStream { continuation in
            let task = Task {
                do {
                    var req = URLRequest(url: url)
                    req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
                    req.setValue("text/event-stream", forHTTPHeaderField: "Accept")
                    // 事件可能隔很久才來一個;這是閒置上限,不是整條連線的上限
                    req.timeoutInterval = 24 * 3600
                    let (bytes, response) = try await URLSession.shared.bytes(for: req)
                    let code = (response as? HTTPURLResponse)?.statusCode ?? 0
                    guard code == 200 else { throw ClientError.transport("事件連線 HTTP \(code)") }
                    var parser = SSEParser()
                    for try await line in bytes.lines {
                        if let event = parser.feed(line) { continuation.yield(event) }
                    }
                    continuation.finish()
                } catch {
                    continuation.finish(throwing: error)
                }
            }
            continuation.onTermination = { _ in task.cancel() }
        }
    }
}
