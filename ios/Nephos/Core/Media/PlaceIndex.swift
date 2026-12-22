/// Feed assets newest first. Cells group nearby captures, but the pin always
/// represents an actual capture, never a cell center or an averaged position.
struct PlaceIndex: Sendable {
    struct Cell: Hashable, Sendable {
        let row: Int
        let column: Int
    }

    struct Place: Identifiable, Sendable {
        let id: Cell
        let latitude: Double
        let longitude: Double
        fileprivate(set) var identifiers: [String]
    }

    private(set) var places: [Place] = []
    private var positions: [Cell: Int] = [:]

    func place(for id: Cell) -> Place? {
        positions[id].map { places[$0] }
    }

    func markers(limit: Int) -> ArraySlice<Place> {
        places.prefix(max(0, limit))
    }

    mutating func add(identifier: String, latitude: Double, longitude: Double) {
        guard (-90...90).contains(latitude), (-180...180).contains(longitude) else { return }
        // Hundredths of a degree (~1.1 km north/south). Wrap the date line.
        let row = Int((latitude * 100).rounded())
        let column = Int((longitude * 100).rounded())
        let id = Cell(row: row, column: column == 18_000 ? -18_000 : column)
        if let index = positions[id] {
            places[index].identifiers.append(identifier)
        } else {
            positions[id] = places.count
            places.append(Place(id: id, latitude: latitude, longitude: longitude, identifiers: [identifier]))
        }
    }
}
