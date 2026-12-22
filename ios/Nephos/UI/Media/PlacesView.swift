import MapKit
import SwiftUI

struct PlacesPreview: View {
    let model: PlacesModel

    var body: some View {
        Group {
            if model.index.places.isEmpty {
                PlacesPlaceholder(model: model)
            } else {
                Map(interactionModes: []) {
                    ForEach(model.index.markers(limit: 12)) { place in
                        Marker(place.label, coordinate: place.coordinate)
                    }
                }
                .mapStyle(.standard(pointsOfInterest: .excludingAll))
                .accessibilityElement(children: .ignore)
                .accessibilityLabel("Map of recent photo and video locations")
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .background(MediaStyle.surface)
        .allowsHitTesting(false)
    }
}

struct PlacesView: View {
    let model: PlacesModel
    @State private var selection: PlaceIndex.Cell?

    var body: some View {
        Group {
            if model.index.places.isEmpty {
                PlacesPlaceholder(model: model)
            } else {
                List {
                    Map {
                        ForEach(model.index.markers(limit: 48)) { place in
                            Annotation(place.label, coordinate: place.coordinate) {
                                Button {
                                    selection = place.id
                                } label: {
                                    Text(place.identifiers.count, format: .number)
                                        .font(.subheadline.bold())
                                        .padding(.horizontal, 10)
                                        .frame(minWidth: 36, minHeight: 36)
                                        .background(MediaStyle.accent, in: Capsule())
                                        .foregroundStyle(MediaStyle.background)
                                        .frame(minWidth: 44, minHeight: 44)
                                        .contentShape(Rectangle())
                                }
                                .buttonStyle(.plain)
                                .accessibilityLabel(place.label)
                                .accessibilityValue("Items: \(place.identifiers.count)")
                            }
                            .annotationTitles(.hidden)
                        }
                    }
                    .mapStyle(.standard(pointsOfInterest: .excludingAll))
                    .frame(height: 280)
                    .listRowInsets(EdgeInsets())

                    Section {
                        ForEach(model.index.places) { place in
                            Button {
                                selection = place.id
                            } label: {
                                HStack {
                                    Label(place.label, systemImage: "mappin.and.ellipse")
                                    Spacer()
                                    Text(place.identifiers.count, format: .number)
                                        .foregroundStyle(MediaStyle.secondary)
                                    Image(systemName: "chevron.right")
                                        .font(.caption.bold())
                                        .foregroundStyle(MediaStyle.secondary)
                                }
                                .frame(minHeight: 44)
                            }
                            .foregroundStyle(MediaStyle.text)
                            .accessibilityIdentifier("places.location")
                        }
                    } header: {
                        Text(model.isLimited ? "Locations in selected Photos" : "All locations")
                    } footer: {
                        if model.index.places.count > 48 {
                            Text("The map shows the 48 most recent locations.")
                        }
                    }
                }
            }
        }
        .navigationTitle("Places")
        .tint(MediaStyle.accent)
        .navigationDestination(item: $selection) { id in
            if let place = model.index.place(for: id) {
                PlaceGrid(place: place)
                    .navigationTitle(place.label)
                    .navigationBarTitleDisplayMode(.inline)
            } else if model.isLoading {
                ProgressView()
            } else {
                ContentUnavailableView("Location unavailable", systemImage: "mappin.slash")
            }
        }
    }
}

private struct PlacesPlaceholder: View {
    let model: PlacesModel

    var body: some View {
        Group {
            if model.isLoading {
                ProgressView("Finding locations…")
            } else if !model.hasAccess {
                Label("Photos access required", systemImage: "photo")
            } else if model.isLimited {
                Label("No locations in selected Photos", systemImage: "mappin.slash")
            } else {
                Label("No photos or videos with locations", systemImage: "mappin.slash")
            }
        }
        .font(.subheadline)
        .foregroundStyle(MediaStyle.secondary)
        .padding()
    }
}

extension PlaceIndex.Place {
    fileprivate var coordinate: CLLocationCoordinate2D {
        CLLocationCoordinate2D(latitude: latitude, longitude: longitude)
    }

    fileprivate var label: String {
        let format = FloatingPointFormatStyle<Double>.number.precision(.fractionLength(3))
        return "\(latitude.formatted(format))°, \(longitude.formatted(format))°"
    }
}
