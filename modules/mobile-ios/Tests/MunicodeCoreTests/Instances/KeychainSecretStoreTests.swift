// SPDX-License-Identifier: MPL-2.0

import Foundation
import Security
import Testing
@testable import MunicodeCore

private final class InMemoryKeychainOperations: KeychainOperations, @unchecked Sendable {
    private let items = LockedValue<[String: Data]>([:])
    private let addedAttributes = LockedValue<(String?, String?, String?, String?)?>(nil)

    var lastAddedAttributes: (itemClass: String?, service: String?, account: String?, accessible: String?)? {
        addedAttributes.get().map {
            (itemClass: $0.0, service: $0.1, account: $0.2, accessible: $0.3)
        }
    }

    func add(_ attributes: CFDictionary) -> OSStatus {
        guard let account = value(kSecAttrAccount, in: attributes) as? String,
              let data = value(kSecValueData, in: attributes) as? Data else {
            return errSecParam
        }
        addedAttributes.set((
            value(kSecClass, in: attributes) as? String,
            value(kSecAttrService, in: attributes) as? String,
            account,
            value(kSecAttrAccessible, in: attributes) as? String))
        return items.mutate {
            guard $0[account] == nil else {
                return errSecDuplicateItem
            }
            $0[account] = data
            return errSecSuccess
        }
    }

    func update(_ query: CFDictionary, attributes: CFDictionary) -> OSStatus {
        guard let account = value(kSecAttrAccount, in: query) as? String,
              let data = value(kSecValueData, in: attributes) as? Data else {
            return errSecParam
        }
        return items.mutate {
            guard $0[account] != nil else {
                return errSecItemNotFound
            }
            $0[account] = data
            return errSecSuccess
        }
    }

    func copyMatching(_ query: CFDictionary, result: UnsafeMutablePointer<CFTypeRef?>?) -> OSStatus {
        guard let account = value(kSecAttrAccount, in: query) as? String else {
            return errSecParam
        }
        guard let data = items.get()[account] else {
            return errSecItemNotFound
        }
        result?.pointee = data as CFData
        return errSecSuccess
    }

    func delete(_ query: CFDictionary) -> OSStatus {
        guard let account = value(kSecAttrAccount, in: query) as? String else {
            return errSecParam
        }
        return items.mutate {
            guard $0.removeValue(forKey: account) != nil else {
                return errSecItemNotFound
            }
            return errSecSuccess
        }
    }

    private func value(_ key: CFString, in dictionary: CFDictionary) -> Any? {
        (dictionary as NSDictionary)[key as String]
    }
}

@Suite("Keychain secret store")
struct KeychainSecretStoreTests {
    @Test func insertsUpdatesReadsAndDeletesSecrets() throws {
        let operations = InMemoryKeychainOperations()
        let store = KeychainSecretStore(operations: operations)
        let id = UUID()

        #expect(try store.secret(for: id) == nil)
        try store.setSecret("first-token", for: id)
        #expect(try store.secret(for: id) == "first-token")
        #expect(operations.lastAddedAttributes?.itemClass == (kSecClassGenericPassword as String))
        #expect(operations.lastAddedAttributes?.service == KeychainSecretStore.service)
        #expect(operations.lastAddedAttributes?.account == id.uuidString)
        #expect(
            operations.lastAddedAttributes?.accessible
                == (kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly as String))

        try store.setSecret("replacement-token", for: id)
        #expect(try store.secret(for: id) == "replacement-token")

        try store.deleteSecret(for: id)
        #expect(try store.secret(for: id) == nil)
        try store.deleteSecret(for: id)
    }
}
