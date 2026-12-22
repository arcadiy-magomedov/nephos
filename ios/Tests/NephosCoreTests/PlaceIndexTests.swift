import Testing

@testable import NephosCore

struct PlaceIndexTests {
    @Test func groupsAcrossPagesAndPinsTheNewestCapture() throws {
        var index = PlaceIndex()
        index.add(identifier: "photo", latitude: -33.861, longitude: 151.201)
        index.add(identifier: "other", latitude: -33.88, longitude: 151.20)
        for number in 0..<600 {
            index.add(identifier: "video-\(number)", latitude: -33.863, longitude: 151.204)
        }

        #expect(index.places.count == 2)
        let first = try #require(index.places.first)
        #expect(first.latitude == -33.861)
        #expect(first.longitude == 151.201)
        #expect(first.identifiers.count == 601)
        #expect(first.identifiers.first == "photo")
        #expect(index.place(for: first.id)?.identifiers.last == "video-599")
    }

    @Test func markerLimitDoesNotDropBrowsablePlaces() throws {
        var index = PlaceIndex()
        for number in 0..<100 {
            index.add(identifier: "\(number)", latitude: 0, longitude: Double(number))
        }

        #expect(index.markers(limit: 0).isEmpty)
        #expect(index.markers(limit: 12).map(\.longitude) == (0..<12).map { Double($0) })
        let last = try #require(index.places.last)
        #expect(index.place(for: last.id)?.identifiers == ["99"])
    }

    @Test func rejectsInvalidCoordinatesAndWrapsTheDateLine() {
        var index = PlaceIndex()
        index.add(identifier: "bad", latitude: .nan, longitude: 0)
        index.add(identifier: "bad", latitude: -91, longitude: 0)
        index.add(identifier: "bad", latitude: 0, longitude: .infinity)
        index.add(identifier: "bad", latitude: 0, longitude: 181)
        index.add(identifier: "east", latitude: 0, longitude: 180)
        index.add(identifier: "west", latitude: 0, longitude: -180)

        #expect(index.places.map(\.identifiers) == [["east", "west"]])
    }
}
