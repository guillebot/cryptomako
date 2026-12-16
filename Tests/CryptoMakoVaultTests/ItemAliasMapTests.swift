@testable import CryptoMakoVault
import XCTest

/// Finder items keep their identifier across rename/move (ItemAliasMap).
final class ItemAliasMapTests: XCTestCase {
    func testRenamedFileKeepsItsIdentifier() {
        var map = ItemAliasMap()
        map.recordMove(emitted: "f:P/A.c9r", newNatural: "f:P/B.c9r")
        XCTAssertEqual(map.emitted(for: "f:P/B.c9r").id, "f:P/A.c9r")
        XCTAssertEqual(map.natural(for: "f:P/A.c9r"), "f:P/B.c9r")
        // Rename again: still the first identifier.
        map.recordMove(emitted: "f:P/A.c9r", newNatural: "f:Q/C.c9r")
        XCTAssertEqual(map.emitted(for: "f:Q/C.c9r").id, "f:P/A.c9r")
        XCTAssertEqual(map.emitted(for: "f:P/B.c9r").id, "f:P/B.c9r")
        // Back to the original name: no alias left.
        map.recordMove(emitted: "f:P/A.c9r", newNatural: "f:P/A.c9r")
        XCTAssertTrue(map.isEmpty)
        XCTAssertEqual(map.emitted(for: "f:P/A.c9r").id, "f:P/A.c9r")
    }

    func testNewItemUnderARenamedItemsOldNameGetsItsOwnIdentifier() {
        var map = ItemAliasMap()
        map.recordMove(emitted: "f:P/A.c9r", newNatural: "f:P/B.c9r")
        let fresh = map.emitted(for: "f:P/A.c9r", mint: { "a:1" })
        XCTAssertEqual(fresh.id, "a:1")
        XCTAssertTrue(fresh.changed)
        XCTAssertEqual(map.natural(for: "a:1"), "f:P/A.c9r")
        XCTAssertEqual(map.emitted(for: "f:P/A.c9r").id, "a:1", "stable once minted")
        XCTAssertEqual(map.natural(for: "f:P/A.c9r"), "f:P/B.c9r")
    }

    func testMovedFolderMapsEverySpellingByFolderId() {
        var map = ItemAliasMap()
        map.recordMove(emitted: "d:OLD/X", newNatural: "d:NEW/X")
        XCTAssertEqual(map.emitted(for: "d:NEW/X").id, "d:OLD/X")
        XCTAssertEqual(map.emitted(for: "d:/X").id, "d:OLD/X", "children's parent references")
        XCTAssertEqual(map.natural(for: "d:OLD/X"), "d:NEW/X")
        map.remove(emitted: "d:OLD/X")
        XCTAssertTrue(map.isEmpty)
        XCTAssertEqual(map.emitted(for: "d:NEW/X").id, "d:NEW/X")
    }

    func testRoundTripsThroughJSON() throws {
        var map = ItemAliasMap()
        map.recordMove(emitted: "f:P/A.c9r", newNatural: "f:P/B.c9r")
        let data = try JSONEncoder().encode(map)
        XCTAssertEqual(try JSONDecoder().decode(ItemAliasMap.self, from: data), map)
    }
}
