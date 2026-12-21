import Foundation

extension SQLiteUploadRepository {
    func backups(for ids: [String], scope: String) throws -> [UUID: UUID] {
        var result: [UUID: UUID] = [:]
        for item in try items(localIdentifiers: ids, scope: scope) where item.phase == .succeeded && item.committed {
            result[item.resourceSetID] = item.primaryResource?.id
        }
        return result
    }
}

struct Timeline: Sendable {
    enum Filter: String, CaseIterable, Sendable {
        case all = "All"
        case photos = "Photos"
        case videos = "Videos"
        case shared = "Shared"
    }

    private(set) var sections: [LocalMediaDay] = []
    private(set) var items: [LocalMediaItem] = []
    private var positions: [String: Int] = [:]

    mutating func append(_ page: ArraySlice<LocalMediaItem>, calendar: Calendar = .current) {
        guard !page.isEmpty else { return }
        let start = items.count
        items.append(contentsOf: page)
        for index in start..<items.count { positions[items[index].id] = index }
        // A page boundary can split a singleton into a busy day. Reconsider only the last section.
        var days: [LocalMediaDay] = []
        if let tail = sections.last, tail.isRange || tail.items.count == 1 {
            sections.removeLast()
            days = LocalMediaDay.group(tail.items, calendar: calendar)
        }
        LocalMediaDay.append(Array(page), to: &days, calendar: calendar)
        for day in days {
            if let last = sections.indices.last, sections[last].id == day.id {
                sections[last].items.append(contentsOf: day.items)
            } else if day.items.count == 1, day.id != nil, let last = sections.indices.last,
                sections[last].items.count < 6, sections[last].items.count == 1 || sections[last].isRange
            {
                sections[last].items.append(contentsOf: day.items)
            } else {
                sections.append(day)
            }
        }
    }

    func neighbor(of item: LocalMediaItem, offset: Int) -> LocalMediaItem? {
        guard let index = positions[item.id], items.indices.contains(index + offset) else { return nil }
        return items[index + offset]
    }

    static func merge(
        local: [LocalMediaItem], remote: [LocalMediaItem], backups: [UUID: UUID],
        filter: Filter = .all, calendar: Calendar = .current, moreLocal: Bool = false, moreRemote: Bool = false
    ) async throws -> Timeline {
        // Don't display the tail of a faster source ahead of unseen, newer captures in the other.
        let boundary = max(
            moreLocal ? local.last?.capturedAt ?? .distantPast : .distantPast,
            moreRemote ? remote.last?.capturedAt ?? .distantPast : .distantPast)
        var merged: [LocalMediaItem] = []
        merged.reserveCapacity(local.count + remote.count)
        var localIndex = 0
        var seen = Set<UUID>()
        for item in remote {
            try Task.checkCancellation()
            if (item.capturedAt ?? .distantPast) < boundary { break }
            guard let source = item.remote, seen.insert(source.assetID).inserted else { continue }
            if filter == .shared && source.sharedBy == nil { continue }
            if filter == .videos && item.kind != .video { continue }
            if filter == .photos && item.kind != .photo { continue }
            if source.sharedBy == nil, let set = source.resourceSetID, backups[set] == source.assetID { continue }
            while localIndex < local.count,
                (local[localIndex].capturedAt ?? .distantPast) >= (item.capturedAt ?? .distantPast)
            {
                merged.append(local[localIndex])
                localIndex += 1
            }
            merged.append(item)
        }
        merged.append(contentsOf: local[localIndex...].prefix { ($0.capturedAt ?? .distantPast) >= boundary })
        var result = Timeline()
        for start in stride(from: 0, to: merged.count, by: 512) {
            try Task.checkCancellation()
            result.append(merged[start..<min(start + 512, merged.count)], calendar: calendar)
        }
        return result
    }
}
