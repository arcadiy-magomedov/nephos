import Foundation

struct LocalMediaDay: Identifiable, Equatable, Sendable {
    let id: Date?
    var items: [LocalMediaItem]
    var isRange: Bool {
        guard let id, let oldest = items.last?.capturedAt else { return false }
        return oldest < id
    }

    static func group(_ items: [LocalMediaItem], calendar: Calendar = .current) -> [LocalMediaDay] {
        var days: [LocalMediaDay] = []
        append(items, to: &days, calendar: calendar)
        return days
    }

    static func append(_ items: [LocalMediaItem], to days: inout [LocalMediaDay], calendar: Calendar = .current) {
        var interval: DateInterval?
        for item in items {
            let day = item.capturedAt.map { date in
                if let interval, date >= interval.start, date < interval.end { return interval.start }
                interval = calendar.dateInterval(of: .day, for: date)
                return interval?.start ?? calendar.startOfDay(for: date)
            }
            if let last = days.indices.last, days[last].id == day {
                days[last].items.append(item)
            } else {
                days.append(LocalMediaDay(id: day, items: [item]))
            }
        }
    }
}
