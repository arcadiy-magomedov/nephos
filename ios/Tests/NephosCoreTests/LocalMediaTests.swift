import Foundation
import Testing
import XCTest

@testable import NephosCore

final class LocalMediaTests: XCTestCase {
    func testChronologyGroupsInTheUsersCalendarAndPreservesAssetIdentity() {
        var calendar = Calendar(identifier: .gregorian)
        calendar.timeZone = TimeZone(secondsFromGMT: -5 * 3600)!
        let midnightUTC = Date(timeIntervalSince1970: 1_767_225_600)
        let items = [
            item("newer", midnightUTC.addingTimeInterval(6 * 3600)),
            item("older", midnightUTC.addingTimeInterval(4 * 3600)),
            item("same-day", midnightUTC),
            item("unknown", nil),
        ]
        let groups = LocalMediaDay.group(items, calendar: calendar)
        XCTAssertEqual(groups.map { $0.items.map(\.id) }, [["newer"], ["older", "same-day"], ["unknown"]])
        XCTAssertNil(groups.last?.id)
        XCTAssertEqual(groups.first?.id, calendar.startOfDay(for: items[0].capturedAt!))
    }

    func testPageAppendJoinsPartialDaysAcrossDaylightSavingAndUnknownDates() throws {
        var calendar = Calendar(identifier: .gregorian)
        calendar.timeZone = try XCTUnwrap(TimeZone(identifier: "America/New_York"))
        let midnight = try XCTUnwrap(calendar.date(from: DateComponents(year: 2026, month: 3, day: 8)))
        let next = try XCTUnwrap(calendar.date(byAdding: .day, value: 1, to: midnight))
        let items = [
            item("new", next), item("late", next.addingTimeInterval(-1)), item("early", midnight),
            item("before", midnight.addingTimeInterval(-1)), item("unknown1", nil), item("unknown2", nil),
        ]
        var days: [LocalMediaDay] = []
        for page in [Array(items.prefix(2)), [], Array(items[2...4]), Array(items.suffix(1))] {
            LocalMediaDay.append(page, to: &days, calendar: calendar)
        }
        XCTAssertEqual(
            days.map { $0.items.map(\.id) }, [["new"], ["late", "early"], ["before"], ["unknown1", "unknown2"]])
        XCTAssertEqual(days, LocalMediaDay.group(items, calendar: calendar))
    }

    func testDurationSupportsLongVideosAndUnknownValues() {
        XCTAssertEqual(LocalMediaItem.playbackTime(12.8), "0:12")
        XCTAssertEqual(LocalMediaItem.playbackTime(3601), "1:00:01")
        XCTAssertEqual(LocalMediaItem.playbackTime(.nan), "0:00")
        XCTAssertEqual(LocalMediaItem.playbackTime(-1), "0:00")
    }

    func testSparseRangeSeparatesBusyDayAcrossPages() {
        let date = Date(timeIntervalSince1970: 1_800_000_000)
        let day = 86_400.0
        let items = [
            item("first", date), item("second", date - day), item("third", date - 4 * day),
            item("busy", date - 4 * day), item("last", date - 10 * day), item("unknown", nil),
        ]
        var timeline = Timeline()
        timeline.append(items.prefix(3))
        timeline.append(items.dropFirst(3))
        XCTAssertEqual(
            timeline.sections.map { $0.items.map(\.id) },
            [
                ["first", "second"], ["third", "busy"], ["last"], ["unknown"],
            ])
        XCTAssertTrue(timeline.sections[0].isRange)
        XCTAssertFalse(timeline.sections[1].isRange)
    }

    private func item(_ id: String, _ date: Date?) -> LocalMediaItem {
        LocalMediaItem(
            id: id, kind: .photo, capturedAt: date, modifiedAt: nil, duration: 0, pixelWidth: 100, pixelHeight: 100)
    }

    struct TimelineTests {
        @Test
        func preservesIndependentSharesAndRestoresRemoteAfterLocalRemoval() async throws {
            let set = UUID()
            let asset = UUID()
            let date = Date()
            let local = LocalMediaItem(
                id: "local", kind: .photo, capturedAt: date, modifiedAt: nil, duration: 0, pixelWidth: 20,
                pixelHeight: 20)
            var backup = LocalMediaItem(
                id: "backup", kind: .photo, capturedAt: date, modifiedAt: nil, duration: 0, pixelWidth: 0,
                pixelHeight: 0)
            backup.remote = .init(assetID: asset, resourceSetID: set, sharedBy: nil, hasPreview: true)
            var share = LocalMediaItem(
                id: "share", kind: .photo, capturedAt: date + 5, modifiedAt: nil, duration: 0, pixelWidth: 0,
                pixelHeight: 0)
            share.remote = .init(assetID: UUID(), resourceSetID: set, sharedBy: "Alex", hasPreview: true)
            let page = [share, share, backup]
            let merged = try await Timeline.merge(local: [local], remote: page, backups: [set: asset])
            #expect(merged.items.map(\.id) == ["share", "local"])
            #expect(merged.neighbor(of: local, offset: -1) == share)
            let server = try await Timeline.merge(local: [], remote: page, backups: [:])
            #expect(server.items.map(\.id) == ["share", "backup"])
            let shared = try await Timeline.merge(local: [], remote: page, backups: [:], filter: .shared)
            #expect(shared.items == [share])
            let partial = try await Timeline.merge(local: [local], remote: [share], backups: [:], moreRemote: true)
            #expect(partial.items == [share])
        }
    }
}

struct PlaybackTimeTests {
    @Test(
        "Playback time truncates fractional seconds at minute and hour boundaries",
        arguments: [
            (0.0, "0:00"), (59.9, "0:59"), (60.0, "1:00"), (3599.9, "59:59"),
            (3600.0, "1:00:00"), (3601.9, "1:00:01"), (TimeInterval.infinity, "0:00"),
        ])
    func playbackTime(seconds: TimeInterval, expected: String) {
        let formatted = LocalMediaItem.playbackTime(seconds)

        #expect(formatted == expected)
    }
}
