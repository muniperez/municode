// SPDX-License-Identifier: MPL-2.0

import Foundation
import Testing
@testable import MunicodeCore

@Suite("Instance store")
struct InstanceStoreTests {
    @Test func addsSwitchesRemovesAndPersistsWithoutSecrets() async throws {
        let suiteName = "InstanceStoreTests.\(UUID().uuidString)"
        let defaults = try #require(UserDefaults(suiteName: suiteName))
        defer { defaults.removePersistentDomain(forName: suiteName) }

        let secrets = MockSecretStore()
        let store = try InstanceStore(secretStore: secrets, userDefaultsSuiteName: suiteName)
        let first = MockFixtures.instance
        let second = MockFixtures.readOnlyInstance

        try await store.add(first, token: "first-secret")
        try await store.add(second, token: "second-secret")
        #expect(await store.activeInstanceId() == second.id)
        #expect(secrets.all == [first.id: "first-secret", second.id: "second-secret"])

        try await store.setActive(first.id)
        #expect(try await store.activeSession()?.context.token == "first-secret")

        try await store.setActive(second.id)
        try await store.remove(second.id)
        #expect(await store.instances() == [first])
        #expect(await store.activeInstanceId() == first.id)
        #expect(secrets.all == [first.id: "first-secret"])

        let reloaded = try InstanceStore(secretStore: secrets, userDefaultsSuiteName: suiteName)
        #expect(await reloaded.instances() == [first])
        #expect(await reloaded.activeInstanceId() == first.id)
        #expect(try await reloaded.activeSession()?.context.token == "first-secret")
    }

    @Test func activeSessionIsNilWhenTheSecretIsMissing() async throws {
        let suiteName = "InstanceStoreTests.\(UUID().uuidString)"
        let defaults = try #require(UserDefaults(suiteName: suiteName))
        defer { defaults.removePersistentDomain(forName: suiteName) }

        let secrets = MockSecretStore()
        let store = try InstanceStore(secretStore: secrets, userDefaultsSuiteName: suiteName)
        try await store.add(MockFixtures.instance, token: MockFixtures.token)
        try secrets.deleteSecret(for: MockFixtures.instance.id)

        #expect(try await store.activeSession() == nil)
    }

    @Test func descriptionsRedactTokens() {
        let context = APIContext(
            apiBaseURL: MockFixtures.apiBaseURL,
            token: "secret-that-must-not-appear",
            organizationId: MockFixtures.organization.id)

        #expect(!context.description.contains(context.token))
        #expect(!context.debugDescription.contains(context.token))
        #expect(context.description.contains("<redacted>"))
    }
}
