#!/usr/bin/env python3
"""Verify bounded upload reservations without allocating files or filling the host disk."""

import hashlib
import runpy
import uuid

import smoke

media = runpy.run_path(str(smoke.ROOT / "scripts/media-smoke.py"))
with media["account"]() as (token, _subject, library, uploads):
    sessions = []
    for _ in range(8):
        identifier = str(uuid.uuid4())
        uploads.append(identifier)
        request = {
            "id": identifier,
            "libraryId": library,
            "fileName": "reserved.bin",
            "mediaType": "application/octet-stream",
            "size": 8 * 1024**3,
            "sha256": hashlib.sha256(identifier.encode()).hexdigest(),
        }
        sessions.append(smoke.request(smoke.API + "/v1/uploads", token=token, data=request))
    refused = {**request, "id": str(uuid.uuid4()), "size": 1}
    result = smoke.request(smoke.API + "/v1/uploads", token=token, data=refused, expected=507)
    assert "budget" in result["title"]
    smoke.request(smoke.API + "/v1/uploads/" + refused["id"], token=token, expected=404)
    smoke.request(smoke.API + "/v1/uploads/" + sessions[0]["id"], token=token, method="DELETE", expected=204)
    admitted = smoke.request(smoke.API + "/v1/uploads", token=token, data=refused)
    assert admitted["state"] == "uploading"
    for session in [*sessions[1:], admitted]:
        smoke.request(smoke.API + "/v1/uploads/" + session["id"], token=token, method="DELETE", expected=204)
print("PASS: Catalog reserves bounded capacity, refuses excess admission, and releases cancelled reservations.")
