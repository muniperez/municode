// SPDX-License-Identifier: MPL-2.0

import Foundation
import Testing
@testable import MunicodeCore
@testable import MunicodeFeatures

@MainActor
struct CreateWorkspaceViewModelTests {
    private func makeViewModel(
        api: MockMunicodeAPIClient = MockMunicodeAPIClient(),
        key: @escaping @Sendable () -> String = { "test-key" }
    ) -> CreateWorkspaceViewModel {
        CreateWorkspaceViewModel(session: MockFixtures.session, api: api, makeIdempotencyKey: key)
    }

    private func load(_ viewModel: CreateWorkspaceViewModel) async {
        await viewModel.loadSelections()
    }

    @Test
    func validatesNameBoundsAndControlCharacters() async {
        let viewModel = makeViewModel()
        await load(viewModel)

        viewModel.setName(" \n ")
        #expect(!viewModel.isNameValid)
        viewModel.setName(String(repeating: "a", count: CreateDevelopmentWorkspaceRequest.nameMaxLength + 1))
        #expect(!viewModel.isNameValid)
        viewModel.setName("safe\u{0000}name")
        #expect(!viewModel.isNameValid)
        viewModel.setName("  valid workspace  ")
        #expect(viewModel.isNameValid)
        #expect(viewModel.trimmedName == "valid workspace")
    }

    @Test
    func validatesStorageBounds() async {
        let viewModel = makeViewModel()
        await load(viewModel)

        viewModel.setVolumeSizeText("9")
        #expect(!viewModel.isVolumeValid)
        viewModel.setVolumeSizeText("10001")
        #expect(!viewModel.isVolumeValid)
        viewModel.setVolumeSizeText("10")
        #expect(viewModel.isVolumeValid)
        viewModel.setVolumeSizeText("10000")
        #expect(viewModel.isVolumeValid)
        viewModel.setVolumeSizeText("10.5")
        #expect(!viewModel.isVolumeValid)
    }

    @Test
    func selectsSingleDefaultBeforeSingleOptionAndLeavesMultipleNonDefaultsUnselected() async {
        let api = MockMunicodeAPIClient()
        let singleDefault = WorkspaceSelections(
            available: true,
            options: [
                MockFixtures.defaultOption,
                WorkspaceSelectionOption(
                    imageId: "other-image", imageName: "Other", profile: "other", planId: "other-plan",
                    planName: "Other", providerAccountName: "Other", region: "iad", sku: "other", cpuCount: 2,
                    memoryGiB: 4, computeHourlyRate: Decimal(string: "0.01")!, isDefault: false),
            ])
        api.stub { $0.getSelections = { _, _ in singleDefault } }
        let viewModel = makeViewModel(api: api)
        await load(viewModel)
        #expect(viewModel.selectedOptionKey == MockFixtures.defaultOption.selectionKey)

        let singleOption = WorkspaceSelections(available: true, options: [MockFixtures.largeOption])
        api.stub { $0.getSelections = { _, _ in singleOption } }
        await load(viewModel)
        #expect(viewModel.selectedOptionKey == MockFixtures.largeOption.selectionKey)

        let multiple = WorkspaceSelections(
            available: true, options: [MockFixtures.defaultOption, MockFixtures.largeOption].map {
                var option = $0
                option.isDefault = false
                return option
            })
        api.stub { $0.getSelections = { _, _ in multiple } }
        await load(viewModel)
        #expect(viewModel.selectedOptionKey == nil)
    }

    @Test
    func computesDecimalStorageCostAndHidesItWhenRateIsMissing() async {
        let api = MockMunicodeAPIClient()
        api.stub { $0.getSelections = { _, _ in
            WorkspaceSelections(
                available: true, options: [MockFixtures.defaultOption], currency: "USD",
                volumeMonthlyRatePerGb: Decimal(string: "0.125")!)
        } }
        let viewModel = makeViewModel(api: api)
        await load(viewModel)
        viewModel.setVolumeSizeText("20")
        #expect(viewModel.monthlyStorageCost == Decimal(string: "2.500"))

        api.stub { $0.getSelections = { _, _ in
            WorkspaceSelections(available: true, options: [MockFixtures.defaultOption], currency: "USD")
        } }
        await load(viewModel)
        #expect(viewModel.monthlyStorageCost == nil)
    }

    @Test
    func representsUnavailableAndEmptySelectionsWithoutEnablingCreation() async {
        let api = MockMunicodeAPIClient()
        api.stub { $0.getSelections = { _, _ in MockFixtures.unavailableSelections } }
        let viewModel = makeViewModel(api: api)
        await load(viewModel)
        #expect(viewModel.selections?.available == false)
        #expect(viewModel.selections?.unavailableReason == "No provider account is configured.")
        #expect(!viewModel.isFormValid)

        api.stub { $0.getSelections = { _, _ in WorkspaceSelections(available: true, options: []) } }
        await load(viewModel)
        #expect(viewModel.options.isEmpty)
        #expect(!viewModel.isFormValid)
    }

    @Test
    func reusesKeyAfterFailureAndGeneratesNewKeyAfterPayloadChange() async {
        let api = MockMunicodeAPIClient()
        api.stub {
            $0.workspaceError = .transport(code: -1, message: "offline")
        }
        let keys = LockedValue(["first-key", "second-key"])
        let viewModel = makeViewModel(api: api, key: { keys.mutate { $0.isEmpty ? "unexpected-key" : $0.removeFirst() } })
        await load(viewModel)
        viewModel.setName("first")
        _ = await viewModel.create()
        _ = await viewModel.create()
        let failedKeys = api.calls.compactMap { call -> String? in
            guard case let .createWorkspace(request) = call else { return nil }
            return request.idempotencyKey
        }
        #expect(failedKeys == ["first-key", "first-key"])

        api.stub { $0.workspaceError = nil }
        viewModel.setName("second")
        _ = await viewModel.create()
        let successfulKeys = api.calls.compactMap { call -> String? in
            guard case let .createWorkspace(request) = call else { return nil }
            return request.idempotencyKey
        }
        #expect(successfulKeys.last == "second-key")
    }

    @Test
    func staleSelectionReloadsAndClearsInvalidChoice() async {
        let api = MockMunicodeAPIClient()
        let refreshed = WorkspaceSelections(available: true, options: [MockFixtures.largeOption])
        let responses = LockedValue([MockFixtures.selections, refreshed])
        api.stub {
            $0.getSelections = { _, _ in
                responses.mutate { values in values.removeFirst() }
            }
            $0.workspaceError = .http(
                status: 409,
                body: ErrorBody(code: "workspace_plan_invalid", message: "Choose another plan."),
                retryAfterSeconds: nil)
        }
        let viewModel = makeViewModel(api: api)
        await load(viewModel)
        viewModel.setName("stale")
        _ = await viewModel.create()
        #expect(viewModel.selectedOptionKey == refreshed.options[0].selectionKey)
        #expect(viewModel.noticeMessage != nil)
        #expect(api.calls.filter {
            if case .getSelections = $0 { return true }
            return false
        }.count == 2)
    }

    @Test
    func callsSuccessRoutingCallback() async {
        let api = MockMunicodeAPIClient()
        let viewModel = makeViewModel(api: api)
        await load(viewModel)
        viewModel.setName("created")
        var created: DevelopmentWorkspace?
        viewModel.onCreated = { workspace in created = workspace }
        _ = await viewModel.create()
        #expect(created?.name == "created")
    }
}
