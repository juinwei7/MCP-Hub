import XCTest
@testable import MCPHubCore

/// 即時事件的解析與提示的字(Spec 010)。
final class LiveStatusTests: XCTestCase {

    // MARK: - SSE

    func testParsesEventThenData() {
        var parser = SSEParser()
        XCTAssertNil(parser.feed("event: server_status"))
        let event = parser.feed(#"data: {"slug":"a"}"#)
        XCTAssertEqual(event?.name, "server_status")
        XCTAssertEqual(event.map { String(decoding: $0.data, as: UTF8.self) }, #"{"slug":"a"}"#)
    }

    func testWorksWithoutBlankLines() {
        // URLSession 的 lines 會吃掉空行:連續兩個事件之間沒有空行也要分得開
        var parser = SSEParser()
        var names: [String] = []
        for line in ["event: ready", "data: {}", "event: server_status", "data: {}"] {
            if let e = parser.feed(line) { names.append(e.name) }
        }
        XCTAssertEqual(names, ["ready", "server_status"])
    }

    func testDataWithoutEventIsAMessage() {
        var parser = SSEParser()
        XCTAssertEqual(parser.feed("data: {}")?.name, "message")
    }

    func testCommentsAreIgnored() {
        var parser = SSEParser()
        XCTAssertNil(parser.feed(": keep-alive"))
        XCTAssertNil(parser.feed("retry: 1000"))
    }

    // MARK: - server_status

    private func status(_ status: String, reason: String, tools: Int = 12) -> ServerStatusEvent {
        try! JSONDecoder().decode(ServerStatusEvent.self, from: Data("""
            {"slug":"cloud","name":"拾音雲端","status":"\(status)","detail":"",
             "reason":"\(reason)","tool_count":\(tools)}
            """.utf8))
    }

    func testToastForAddUpdateAndOAuth() {
        XCTAssertEqual(status("ok", reason: "added").toastText, "已新增「拾音雲端」,抓到 12 個工具")
        XCTAssertEqual(status("ok", reason: "updated").toastText, "已更新「拾音雲端」,抓到 12 個工具")
        XCTAssertEqual(status("ok", reason: "oauth").toastText, "「拾音雲端」授權完成,抓到 12 個工具")
    }

    func testNoToastForChecksFailuresOrProgress() {
        // 檢查的結果就是那一列本身;失敗的原因留在列上,不用提示說
        XCTAssertNil(status("ok", reason: "check").toastText)
        XCTAssertNil(status("ok", reason: "health").toastText)
        XCTAssertNil(status("error", reason: "added").toastText)
        XCTAssertNil(status("checking", reason: "added").toastText)
    }

    func testZeroToolsIsSaidPlainly() {
        XCTAssertEqual(status("ok", reason: "added", tools: 0).toastText,
                       "已新增「拾音雲端」,但它沒有提供任何工具")
    }

    func testHealthIsNotUserInitiated() {
        XCTAssertFalse(status("error", reason: "health").isUserInitiated)
        XCTAssertTrue(status("error", reason: "check_all").isUserInitiated)
    }

    func testServerKnowsWhenChecking() {
        let server = try! JSONDecoder().decode(HubClient.Server.self, from: Data("""
            {"slug":"a","name":"A","base_url":"http://x/mcp","transport":"http","auth_type":"none",
             "enabled":true,"status":"checking","status_detail":"連線中…","checked_at":"",
             "created_at":"2026-12-14T10:00:00","command":"","args":[],"has_token":false,"has_env":false}
            """.utf8))
        XCTAssertTrue(server.isChecking)
        XCTAssertFalse(server.isErrored)
        XCTAssertFalse(server.isHealthy)
    }
}
