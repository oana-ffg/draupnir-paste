import AppKit

/// The Activity tab: agent slots (never their content) beside the audit
/// log, as read-only tables of plain text.
final class ActivityView: NSView {
    private let slots = TextTable(ActivityRows.slotColumns, widths: [90, 80, 110, 60, 70, 70])
    private let audit = TextTable(ActivityRows.auditColumns, widths: [70, 80, 90, 120, 130, 70])

    init() {
        super.init(frame: .zero)
        let content = row([column([label("Agent slots", 12, .muted, .semibold), slots], spacing: 4),
                           column([label("Audit", 12, .muted, .semibold), audit], spacing: 4)], spacing: 16)
        content.alignment = .top
        content.distribution = .fillProportionally
        content.translatesAutoresizingMaskIntoConstraints = false
        addSubview(content)
        NSLayoutConstraint.activate([
            content.leadingAnchor.constraint(equalTo: leadingAnchor), content.trailingAnchor.constraint(equalTo: trailingAnchor),
            content.topAnchor.constraint(equalTo: topAnchor), content.bottomAnchor.constraint(equalTo: bottomAnchor),
            slots.heightAnchor.constraint(equalToConstant: 148), audit.heightAnchor.constraint(equalToConstant: 148),
            slots.widthAnchor.constraint(equalTo: audit.widthAnchor, multiplier: 0.8)
        ])
    }

    required init?(coder: NSCoder) { fatalError() }

    func show(audit entries: [JSON], slots list: [JSON]) {
        let now = Date.now
        slots.show(list.map { ActivityRows.slot($0, now: now) })
        audit.show(entries.map { ActivityRows.audit($0, now: now) })
    }
}

/// A read-only table of single-line text cells.
final class TextTable: NSScrollView, NSTableViewDataSource, NSTableViewDelegate {
    private let table = NSTableView()
    private(set) var rows: [[String]] = []

    init(_ columns: [String], widths: [CGFloat]) {
        super.init(frame: .zero)
        for (index, (title, width)) in zip(columns, widths).enumerated() {
            let column = NSTableColumn(identifier: .init("\(index)"))
            column.title = title
            column.width = width
            table.addTableColumn(column)
        }
        table.dataSource = self
        table.delegate = self
        table.rowHeight = 18
        table.backgroundColor = .clear
        table.usesAlternatingRowBackgroundColors = false
        table.selectionHighlightStyle = .none
        table.columnAutoresizingStyle = .lastColumnOnlyAutoresizingStyle
        documentView = table
        drawsBackground = false
        hasVerticalScroller = true
        autohidesScrollers = true
        scrollerStyle = .overlay
    }

    required init?(coder: NSCoder) { fatalError() }

    func show(_ rows: [[String]]) {
        self.rows = rows
        table.reloadData()
    }

    func numberOfRows(in tableView: NSTableView) -> Int { rows.count }

    func tableView(_ tableView: NSTableView, viewFor column: NSTableColumn?, row: Int) -> NSView? {
        guard let column, let index = Int(column.identifier.rawValue), rows.indices.contains(row),
              rows[row].indices.contains(index) else { return nil }
        let text = rows[row][index]
        let cell = label(text, 12, .ice)
        cell.toolTip = text
        return cell
    }
}
