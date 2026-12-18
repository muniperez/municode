// SPDX-License-Identifier: MPL-2.0

import Foundation

private struct PersistedInstanceState: Codable, Sendable {
    var instances: [InstanceConfig] = []
    var activeInstanceId: UUID?
}

private protocol InstanceStatePersistence: Sendable {
    func load() throws -> PersistedInstanceState
    func save(_ state: PersistedInstanceState) throws
}

private final class UserDefaultsInstanceStatePersistence: InstanceStatePersistence, @unchecked Sendable {
    private let userDefaults: UserDefaults
    private let key: String

    init(userDefaults: UserDefaults, key: String) {
        self.userDefaults = userDefaults
        self.key = key
    }

    func load() throws -> PersistedInstanceState {
        guard let data = userDefaults.data(forKey: key) else {
            return PersistedInstanceState()
        }
        return try MunicodeJSON.makeDecoder().decode(PersistedInstanceState.self, from: data)
    }

    func save(_ state: PersistedInstanceState) throws {
        userDefaults.set(try MunicodeJSON.makeEncoder().encode(state), forKey: key)
    }
}

private struct FileInstanceStatePersistence: InstanceStatePersistence {
    let fileURL: URL

    func load() throws -> PersistedInstanceState {
        guard FileManager.default.fileExists(atPath: fileURL.path) else {
            return PersistedInstanceState()
        }
        return try MunicodeJSON.makeDecoder().decode(PersistedInstanceState.self, from: Data(contentsOf: fileURL))
    }

    func save(_ state: PersistedInstanceState) throws {
        try FileManager.default.createDirectory(
            at: fileURL.deletingLastPathComponent(), withIntermediateDirectories: true)
        try MunicodeJSON.makeEncoder().encode(state).write(to: fileURL, options: .atomic)
    }
}

public actor InstanceStore: InstanceStoreProtocol {
    public static let defaultUserDefaultsKey = "dev.municode.ios.instances"

    private let secretStore: any SecretStoreProtocol
    private let persistence: any InstanceStatePersistence
    private var state: PersistedInstanceState

    public init(
        secretStore: any SecretStoreProtocol,
        userDefaultsSuiteName: String? = nil,
        key: String = InstanceStore.defaultUserDefaultsKey
    ) throws {
        let userDefaults: UserDefaults
        if let userDefaultsSuiteName {
            guard let suite = UserDefaults(suiteName: userDefaultsSuiteName) else {
                throw InstanceStoreError.invalidUserDefaultsSuite(userDefaultsSuiteName)
            }
            userDefaults = suite
        } else {
            userDefaults = .standard
        }
        let persistence = UserDefaultsInstanceStatePersistence(userDefaults: userDefaults, key: key)
        self.secretStore = secretStore
        self.persistence = persistence
        state = try persistence.load()
    }

    public init(secretStore: any SecretStoreProtocol, fileURL: URL) throws {
        let persistence = FileInstanceStatePersistence(fileURL: fileURL)
        self.secretStore = secretStore
        self.persistence = persistence
        state = try persistence.load()
    }

    public func instances() async -> [InstanceConfig] {
        state.instances
    }

    public func activeInstanceId() async -> UUID? {
        state.activeInstanceId
    }

    public func activeSession() async throws -> ActiveSession? {
        guard
            let activeId = state.activeInstanceId,
            let instance = state.instances.first(where: { $0.id == activeId }),
            let token = try secretStore.secret(for: activeId)
        else {
            return nil
        }
        return ActiveSession(instance: instance, token: token)
    }

    public func add(_ instance: InstanceConfig, token: String) async throws {
        try secretStore.setSecret(token, for: instance.id)

        var updated = state
        if let index = updated.instances.firstIndex(where: { $0.id == instance.id }) {
            updated.instances[index] = instance
        } else {
            updated.instances.append(instance)
        }
        updated.activeInstanceId = instance.id
        try persistence.save(updated)
        state = updated
    }

    public func update(_ instance: InstanceConfig) async throws {
        guard let index = state.instances.firstIndex(where: { $0.id == instance.id }) else {
            return
        }
        var updated = state
        updated.instances[index] = instance
        try persistence.save(updated)
        state = updated
    }

    public func setActive(_ id: UUID) async throws {
        guard state.instances.contains(where: { $0.id == id }) else {
            return
        }
        var updated = state
        updated.activeInstanceId = id
        try persistence.save(updated)
        state = updated
    }

    public func remove(_ id: UUID) async throws {
        try secretStore.deleteSecret(for: id)

        var updated = state
        updated.instances.removeAll { $0.id == id }
        if updated.activeInstanceId == id {
            updated.activeInstanceId = updated.instances.first?.id
        }
        try persistence.save(updated)
        state = updated
    }

    public func token(for id: UUID) async throws -> String? {
        try secretStore.secret(for: id)
    }
}

public enum InstanceStoreError: Error, Sendable, Equatable {
    case invalidUserDefaultsSuite(String)
}
