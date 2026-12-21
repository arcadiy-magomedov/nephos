import Foundation

extension CatalogClient {
    func videoBytes(_ source: LocalMediaItem.Remote, range: Range<Int64>) async throws -> Data {
        guard range.lowerBound >= 0, range.upperBound <= source.size, !range.isEmpty,
            range.count <= 1024 * 1024
        else { throw ClientError.invalid("Invalid video range.") }
        let bounds = "\(range.lowerBound)-\(range.upperBound - 1)"
        var request = try await api.request("v1/assets/\(source.assetID.uuidString)/original")
        request.setValue("bytes=\(bounds)", forHTTPHeaderField: "Range")
        request.setValue("identity", forHTTPHeaderField: "Accept-Encoding")
        request.setValue("video/*", forHTTPHeaderField: "Accept")
        try Task.checkCancellation()
        let result = try await api.authorizedData(request) { request, session in
            let (bytes, response) = try await session.bytes(for: request)
            defer { bytes.task.cancel() }
            try HTTP.check(response, authenticated: true)
            guard let http = response as? HTTPURLResponse, http.statusCode == 206,
                http.value(forHTTPHeaderField: "Content-Range") == "bytes \(bounds)/\(source.size)",
                http.expectedContentLength == Int64(range.count)
            else { throw ClientError.invalid("The server returned an unexpected video range.") }
            var data = Data()
            data.reserveCapacity(range.count)
            for try await byte in bytes {
                guard data.count < range.count else { throw ClientError.invalid("Oversized video range.") }
                data.append(byte)
            }
            guard data.count == range.count else { throw ClientError.invalid("Incomplete video range.") }
            return data
        }
        try Task.checkCancellation()
        guard await !api.invalidated else { throw CancellationError() }
        return result
    }
}
