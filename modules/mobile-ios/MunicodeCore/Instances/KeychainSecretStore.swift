// SPDX-License-Identifier: MPL-2.0

import Foundation
import Security

protocol KeychainOperations: Sendable {
    func add(_ attributes: CFDictionary) -> OSStatus
    func update(_ query: CFDictionary, attributes: CFDictionary) -> OSStatus
    func copyMatching(_ query: CFDictionary, result: UnsafeMutablePointer<CFTypeRef?>?) -> OSStatus
    func delete(_ query: CFDictionary) -> OSStatus
}

struct SystemKeychainOperations: KeychainOperations {
    func add(_ attributes: CFDictionary) -> OSStatus {
        SecItemAdd(attributes, nil)
    }

    func update(_ query: CFDictionary, attributes: CFDictionary) -> OSStatus {
        SecItemUpdate(query, attributes)
    }

    func copyMatching(_ query: CFDictionary, result: UnsafeMutablePointer<CFTypeRef?>?) -> OSStatus {
        SecItemCopyMatching(query, result)
    }

    func delete(_ query: CFDictionary) -> OSStatus {
        SecItemDelete(query)
    }
}

public struct KeychainSecretStore: SecretStoreProtocol {
    static let service = "dev.municode.ios.instance-token"

    private let operations: any KeychainOperations

    public init() {
        operations = SystemKeychainOperations()
    }

    init(operations: any KeychainOperations) {
        self.operations = operations
    }

    public func setSecret(_ secret: String, for instanceId: UUID) throws {
        let data = Data(secret.utf8)
        let status = operations.add([
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: Self.service,
            kSecAttrAccount as String: instanceId.uuidString,
            kSecAttrAccessible as String: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly,
            kSecValueData as String: data,
        ] as CFDictionary)

        if status == errSecDuplicateItem {
            let updateStatus = operations.update(
                baseQuery(for: instanceId),
                attributes: [
                    kSecAttrAccessible as String: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly,
                    kSecValueData as String: data,
                ] as CFDictionary)
            try requireSuccess(updateStatus)
        } else {
            try requireSuccess(status)
        }
    }

    public func secret(for instanceId: UUID) throws -> String? {
        var result: CFTypeRef?
        let status = operations.copyMatching([
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: Self.service,
            kSecAttrAccount as String: instanceId.uuidString,
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne,
        ] as CFDictionary, result: &result)

        if status == errSecItemNotFound {
            return nil
        }
        try requireSuccess(status)
        guard let data = result as? Data, let secret = String(data: data, encoding: .utf8) else {
            throw KeychainSecretStoreError.invalidSecretData
        }
        return secret
    }

    public func deleteSecret(for instanceId: UUID) throws {
        let status = operations.delete(baseQuery(for: instanceId))
        if status != errSecItemNotFound {
            try requireSuccess(status)
        }
    }

    private func baseQuery(for instanceId: UUID) -> CFDictionary {
        [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: Self.service,
            kSecAttrAccount as String: instanceId.uuidString,
        ] as CFDictionary
    }

    private func requireSuccess(_ status: OSStatus) throws {
        guard status == errSecSuccess else {
            throw KeychainSecretStoreError.security(status)
        }
    }
}

enum KeychainSecretStoreError: Error, Equatable {
    case security(OSStatus)
    case invalidSecretData
}
