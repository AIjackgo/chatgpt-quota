import Foundation
import AppKit

struct Idea: Codable, Identifiable, Equatable {
    var id: UUID = UUID()
    var Text: String

    enum CodingKeys: String, CodingKey { case Text }

    init(Text: String) { self.Text = Text }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        Text = try c.decode(String.self, forKey: .Text)
    }

    /// Normalizes CRLF / lone CR to LF so heading lines split correctly
    /// (in Swift "\r\n" is a single Character and would not equal "\n").
    var normalizedText: String {
        Text.replacingOccurrences(of: "\r\n", with: "\n").replacingOccurrences(of: "\r", with: "\n")
    }

    var heading: String {
        let t = normalizedText.drop(while: { $0.isWhitespace })
        return String(t.prefix(while: { $0 != "\n" }))
    }

    var detail: String {
        let t = normalizedText.drop(while: { $0.isWhitespace })
        guard let idx = t.firstIndex(of: "\n") else { return "\(Text.count) 字符" }
        let next = String(t[t.index(after: idx)...].drop(while: { $0.isWhitespace }).prefix(while: { $0 != "\n" }))
        return next.isEmpty ? "\(Text.count) 字符" : next
    }
}

enum FocusTarget { case draft, search }

final class IdeasModel: ObservableObject {
    static let maxIdeas = 250
    static let maxTextLength = 16000

    let demo: Bool
    @Published var entries: [Idea] = []
    @Published var current: Idea?
    @Published var draft: String = ""
    @Published var original: String = ""
    @Published var search: String = ""
    @Published var status: String = ""
    @Published var statusWarning = false
    @Published var focused = false
    @Published var showNarrowList = false
    @Published var canSave = true
    @Published var width: CGFloat = 1060
    @Published var height: CGFloat = 720
    @Published var focusTicket = 0
    @Published var pendingFocus: FocusTarget = .draft
    @Published var selectAllTicket = 0

    private var syncing = false

    init(demo: Bool) {
        self.demo = demo
        loadEntries()
        updateEditor()
    }

    // MARK: Storage

    private func loadEntries() {
        canSave = true
        if demo { return }
        let url = AppPaths.ideasFile
        guard FileManager.default.fileExists(atPath: url.path) else { return }
        do {
            let data = try Data(contentsOf: url)
            let decoded = try JSONDecoder().decode([Idea].self, from: data)
            if decoded.contains(where: { $0.Text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }) {
                canSave = false
            } else {
                entries = decoded
            }
        } catch {
            canSave = false
        }
    }

    private func saveEntries(_ list: [Idea]) -> Bool {
        if !canSave { return false }
        if !demo {
            guard let data = try? JSONEncoder().encode(list) else { return false }
            do {
                try FileManager.default.createDirectory(at: AppPaths.support, withIntermediateDirectories: true)
                try data.write(to: AppPaths.ideasFile, options: .atomic)
            } catch {
                return false
            }
        }
        entries = list
        return true
    }

    // MARK: Derived

    var dirty: Bool { draft != original }
    var over: Bool { draft.count > Self.maxTextLength }
    var hasText: Bool { !draft.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
    var canSaveNow: Bool { dirty && canSave && hasText && !over }
    var narrow: Bool { width < 740 }

    var filtered: [Idea] {
        let q = search.trimmingCharacters(in: .whitespaces)
        if q.isEmpty { return entries }
        return entries.filter { $0.Text.localizedCaseInsensitiveContains(q) }
    }

    var headingText: String { current == nil ? "新灵感" : "编辑灵感" }
    var stateText: String { dirty ? "未保存" : (current != nil ? "已保存" : "草稿") }
    var saveTitle: String { current == nil ? "保存灵感" : "保存修改" }

    var totalText: String {
        let q = search.trimmingCharacters(in: .whitespaces)
        let found = filtered.count
        return q.isEmpty ? "已保存   \(found)" : "搜索结果   \(found) / \(entries.count)"
    }

    var emptyText: String {
        if !filtered.isEmpty { return "" }
        if !canSave { return "无法读取灵感库" }
        if !search.trimmingCharacters(in: .whitespaces).isEmpty { return "没有找到匹配的灵感\n试试其他关键词" }
        return "还没有保存的灵感\n写好后按 ⌘↩ 保存"
    }

    func countText() -> String {
        let f = NumberFormatter()
        f.numberStyle = .decimal
        f.groupingSeparator = ","
        return (f.string(from: NSNumber(value: draft.count)) ?? "\(draft.count)") + " / 16,000"
    }

    // MARK: Editing

    func updateSize(width w: CGFloat, height h: CGFloat) {
        let nw = w.rounded(), nh = h.rounded()
        if nw != width { width = nw }
        if nh != height { height = nh }
    }

    func setDraft(_ text: String) {
        if syncing || text == draft { return }
        draft = text
        updateEditor()
    }

    func setSearch(_ text: String) {
        if syncing || text == search { return }
        search = text
    }

    func message(_ text: String, warning: Bool = false) {
        status = text
        statusWarning = warning
    }

    func updateEditor() {
        if !canSave {
            message("无法读取 ideas.json，已停止写入。请复制草稿并检查文件。", warning: true)
        } else if over {
            message("超出 \(draft.count - Self.maxTextLength) 个字符，请分段保存。仍可复制全文。", warning: true)
        } else if dirty {
            message("内容尚未保存，按 ⌘S 保存。")
        } else {
            message(demo ? "演示模式下的灵感仅保留到程序退出。" : "灵感仅保存在本机，复制后可粘贴到 ChatGPT。")
        }
    }

    func loadIdea(_ item: Idea?) {
        current = item
        syncing = true
        draft = item?.Text ?? ""
        original = draft
        syncing = false
        if item == nil { search = "" }
        updateEditor()
        showNarrowList = false
        focusDraft()
    }

    func requestFocus(_ target: FocusTarget, selectAll: Bool = false) {
        pendingFocus = target
        if selectAll { selectAllTicket += 1 }
        focusTicket += 1
    }

    func focusDraft() {
        if narrow { showNarrowList = false }
        requestFocus(.draft)
    }

    func focusSearch() {
        focused = false
        if narrow { showNarrowList = true }
        requestFocus(.search, selectAll: true)
    }

    func clearSearchAndFocusDraft() {
        syncing = true
        search = ""
        syncing = false
        focusDraft()
    }

    func toggleFocus() {
        if narrow {
            showNarrowList.toggle()
            if showNarrowList { requestFocus(.search) } else { requestFocus(.draft) }
        } else {
            focused.toggle()
            requestFocus(.draft)
        }
    }

    func newIdea() {
        if leaveDraft() { loadIdea(nil) }
    }

    func select(_ item: Idea) {
        if item.id == current?.id { return }
        if !leaveDraft() { return }
        loadIdea(item)
    }

    func clickRow(_ item: Idea) {
        if narrow && item.id == current?.id {
            focusDraft()
        } else {
            select(item)
        }
    }

    func templateText(_ value: String) {
        guard draft.isEmpty else { return }
        draft = value
        updateEditor()
        focusDraft()
    }

    @discardableResult
    func saveIdea() -> Bool {
        guard canSaveNow else { return false }
        if current == nil && entries.count >= Self.maxIdeas {
            message("已保存 250 条灵感，请先复制草稿并整理灵感库。", warning: true)
            focusDraft()
            return false
        }
        var updated = entries
        if let c = current { updated.removeAll { $0.id == c.id } }
        let item = Idea(Text: draft)
        updated.insert(item, at: 0)
        guard saveEntries(updated) else {
            message("保存失败，草稿仍在。请检查存储空间、文件权限和灵感库容量。", warning: true)
            focusDraft()
            return false
        }
        current = item
        original = draft
        syncing = true
        search = ""
        syncing = false
        updateEditor()
        message(demo ? "已暂存到演示列表，退出程序后清除。" : "已保存到本机。按 ⌘N 记录下一条灵感。")
        focusDraft()
        return true
    }

    func copyIdea() {
        let pb = NSPasteboard.general
        pb.clearContents()
        if pb.setString(draft, forType: .string) {
            message(dirty ? "已复制当前全文，修改尚未保存。" : "已复制全文，可粘贴到 ChatGPT。")
        } else {
            message("剪贴板暂时不可用，请稍后再试。", warning: true)
        }
    }

    func deleteIdea() {
        guard let c = current, !dirty else { return }
        let alert = NSAlert()
        alert.messageText = "确认删除当前灵感？删除后无法恢复。"
        alert.addButton(withTitle: "删除")
        alert.addButton(withTitle: "取消")
        NSApp.activate(ignoringOtherApps: true)
        // Default / cancel button should be "取消"; swap so Enter cancels safely.
        if let cancel = alert.buttons.last {
            cancel.keyEquivalent = "\r"
            if let del = alert.buttons.first { del.keyEquivalent = "" }
        }
        if alert.runModal() != .alertFirstButtonReturn { return }
        removeCurrent()
    }

    func removeCurrent() {
        guard let c = current, !dirty else { return }
        var updated = entries
        updated.removeAll { $0.id == c.id }
        guard saveEntries(updated) else {
            message("删除失败，灵感仍然保留。", warning: true)
            return
        }
        loadIdea(nil)
        message("灵感已删除。")
    }

    func leaveDraft() -> Bool {
        if !dirty { return true }
        let alert = NSAlert()
        alert.messageText = demo ? "灵感暂存 · 演示" : "灵感暂存"
        alert.informativeText = "要保存当前修改吗？\n选择“不保存”将放弃修改，选择“取消”继续编辑。"
        alert.addButton(withTitle: "保存")
        alert.addButton(withTitle: "不保存")
        alert.addButton(withTitle: "取消")
        NSApp.activate(ignoringOtherApps: true)
        let result = alert.runModal()
        if result == .alertFirstButtonReturn {
            if canSaveNow { return saveIdea() }
            if !hasText { message("不能保存空白内容，请填写正文或放弃修改。", warning: true) }
            focusDraft()
            return false
        }
        if result == .alertSecondButtonReturn { return true }
        focusDraft()
        return false
    }
}
