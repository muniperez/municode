// SPDX-License-Identifier: MPL-2.0

import Foundation
import MunicodeCore

@MainActor
public final class CreateWorkspaceViewModel {
    public enum CatalogState: Equatable {
        case loading
        case error(String)
        case ready(WorkspaceSelections)
    }

    public private(set) var catalogState: CatalogState = .loading
    public private(set) var isSubmitting = false
    public private(set) var errorMessage: String?
    public private(set) var fieldErrorMessage: String?
    public private(set) var noticeMessage: String?
    public private(set) var selectedOptionKey: String?
    public private(set) var name = ""
    public private(set) var volumeSizeText = String(CreateDevelopmentWorkspaceRequest.defaultVolumeSizeGb)

    public var onChange: (@MainActor () -> Void)?
    public var onWriteDenied: (@MainActor () -> Void)?
    public var onCreated: (@MainActor (DevelopmentWorkspace) -> Void)?
    public var onCancelled: (@MainActor () -> Void)?

    private let session: ActiveSession
    private let api: any MunicodeAPIClientProtocol
    private let makeIdempotencyKey: @Sendable () -> String
    private var idempotencyFingerprint: String?
    private var idempotencyKey: String?
    private var loadGeneration = 0

    public init(
        session: ActiveSession,
        api: any MunicodeAPIClientProtocol,
        makeIdempotencyKey: @escaping @Sendable () -> String = { UUID().uuidString }
    ) {
        self.session = session
        self.api = api
        self.makeIdempotencyKey = makeIdempotencyKey
    }

    public var selections: WorkspaceSelections? {
        guard case let .ready(value) = catalogState else { return nil }
        return value
    }

    public var options: [WorkspaceSelectionOption] {
        guard let selections, selections.available else { return [] }
        return selections.options
    }

    public var selectedOption: WorkspaceSelectionOption? {
        guard let selectedOptionKey else { return nil }
        return options.first { $0.selectionKey == selectedOptionKey }
    }

    public var trimmedName: String { name.trimmingCharacters(in: .whitespacesAndNewlines) }

    public var nameErrorMessage: String? {
        guard !name.isEmpty else { return nil }
        if trimmedName.isEmpty { return "Enter a workspace name." }
        if trimmedName.count > CreateDevelopmentWorkspaceRequest.nameMaxLength {
            return "Use 128 characters or fewer."
        }
        if name.unicodeScalars.contains(where: CharacterSet.controlCharacters.contains) {
            return "Workspace names can't contain control characters."
        }
        return nil
    }

    public var isNameValid: Bool {
        !trimmedName.isEmpty &&
            trimmedName.count <= CreateDevelopmentWorkspaceRequest.nameMaxLength &&
            !name.unicodeScalars.contains(where: CharacterSet.controlCharacters.contains)
    }

    public var volumeSizeGb: Int? {
        guard let value = Int(volumeSizeText.trimmingCharacters(in: .whitespacesAndNewlines)) else { return nil }
        return value
    }

    public var isVolumeValid: Bool {
        guard let volumeSizeGb else { return false }
        return CreateDevelopmentWorkspaceRequest.volumeSizeRange.contains(volumeSizeGb)
    }

    public var volumeErrorMessage: String? {
        guard !volumeSizeText.isEmpty, !isVolumeValid else { return nil }
        return "Use a whole number from 10 to 10,000 GB."
    }

    public var isFormValid: Bool {
        guard case let .ready(value) = catalogState, value.available else { return false }
        return isNameValid && isVolumeValid && selectedOption != nil && !isSubmitting
    }

    public var monthlyStorageCost: Decimal? {
        guard let rate = selections?.volumeMonthlyRatePerGb, let volumeSizeGb, isVolumeValid else { return nil }
        return rate * Decimal(volumeSizeGb)
    }

    public func setName(_ value: String) {
        name = value
        errorMessage = nil
        fieldErrorMessage = nil
        updateIdempotencyPayload()
        notifyChange()
    }

    public func setVolumeSizeText(_ value: String) {
        volumeSizeText = value
        errorMessage = nil
        fieldErrorMessage = nil
        updateIdempotencyPayload()
        notifyChange()
    }

    public func selectOption(selectionKey: String?) {
        selectedOptionKey = options.contains { $0.selectionKey == selectionKey } ? selectionKey : nil
        noticeMessage = nil
        errorMessage = nil
        fieldErrorMessage = nil
        updateIdempotencyPayload()
        notifyChange()
    }

    public func loadSelections() async {
        loadGeneration += 1
        let generation = loadGeneration
        catalogState = .loading
        errorMessage = nil
        notifyChange()

        do {
            let value = try await api.getSelections(session.context, workspaceId: nil)
            guard generation == loadGeneration else { return }
            catalogState = .ready(value)
            reconcileSelection(with: value)
        } catch {
            guard generation == loadGeneration else { return }
            catalogState = .error(Self.message(for: error))
        }
        notifyChange()
    }

    public func create() async -> DevelopmentWorkspace? {
        guard !isSubmitting else { return nil }
        guard isFormValid, let option = selectedOption, let volumeSizeGb else {
            errorMessage = "Enter a name of 1–128 characters, choose an available option, and use 10–10,000 GB of storage."
            notifyChange()
            return nil
        }

        let requestWithoutKey = CreateWorkspacePayload(
            organizationId: session.context.organizationId,
            name: trimmedName,
            imageId: option.imageId,
            profile: option.profile,
            planId: option.planId,
            volumeSizeGb: volumeSizeGb)
        let fingerprint = requestWithoutKey.fingerprint
        if idempotencyFingerprint != fingerprint {
            idempotencyFingerprint = fingerprint
            idempotencyKey = makeIdempotencyKey()
        }
        guard let idempotencyKey else { return nil }

        let request = CreateDevelopmentWorkspaceRequest(
            organizationId: requestWithoutKey.organizationId,
            name: requestWithoutKey.name,
            imageId: requestWithoutKey.imageId,
            profile: requestWithoutKey.profile,
            planId: requestWithoutKey.planId,
            volumeSizeGb: requestWithoutKey.volumeSizeGb,
            idempotencyKey: idempotencyKey,
            startPrimaryVm: true)

        isSubmitting = true
        errorMessage = nil
        fieldErrorMessage = nil
        notifyChange()
        do {
            let workspace = try await api.createWorkspace(session.context, request: request)
            isSubmitting = false
            idempotencyFingerprint = nil
            self.idempotencyKey = nil
            notifyChange()
            onCreated?(workspace)
            return workspace
        } catch {
            isSubmitting = false
            let apiError = error as? MunicodeApiError
            if apiError?.isForbidden == true {
                errorMessage = apiError?.userMessage ?? Self.message(for: error)
                onWriteDenied?()
            } else if apiError?.isStaleSelection == true {
                selectedOptionKey = nil
                noticeMessage = "The size and location you picked is no longer available. Choose another option."
                errorMessage = apiError?.userMessage
                await loadSelections()
                return nil
            } else if apiError?.code == "workspace_volume_size_invalid" {
                fieldErrorMessage = apiError?.userMessage ?? "Use a whole number from 10 to 10,000 GB."
                errorMessage = nil
            } else {
                errorMessage = Self.message(for: error)
            }
            notifyChange()
            return nil
        }
    }

    public func cancel() {
        onCancelled?()
        notifyChange()
    }

    private func reconcileSelection(with value: WorkspaceSelections) {
        let availableOptions = value.available ? value.options : []
        if let selectedOptionKey, availableOptions.contains(where: { $0.selectionKey == selectedOptionKey }) {
            noticeMessage = nil
            return
        }
        if selectedOptionKey != nil {
            self.selectedOptionKey = nil
        }
        guard !availableOptions.isEmpty else { return }
        let defaults = availableOptions.filter(\.isDefault)
        if defaults.count == 1 {
            selectedOptionKey = defaults[0].selectionKey
        } else if availableOptions.count == 1 {
            selectedOptionKey = availableOptions[0].selectionKey
        }
        updateIdempotencyPayload()
    }

    private func updateIdempotencyPayload() {
        guard let option = selectedOption, let volumeSizeGb else {
            idempotencyFingerprint = nil
            return
        }
        let payload = CreateWorkspacePayload(
            organizationId: session.context.organizationId, name: trimmedName, imageId: option.imageId,
            profile: option.profile, planId: option.planId, volumeSizeGb: volumeSizeGb)
        if idempotencyFingerprint != payload.fingerprint {
            idempotencyKey = nil
            idempotencyFingerprint = nil
        }
    }

    private func notifyChange() {
        onChange?()
    }

    private static func message(for error: Error) -> String {
        if let apiError = error as? MunicodeApiError { return apiError.userMessage }
        return (error as NSError).localizedDescription
    }
}

private struct CreateWorkspacePayload: Hashable, Sendable {
    let organizationId: String
    let name: String
    let imageId: String
    let profile: String
    let planId: String
    let volumeSizeGb: Int

    var fingerprint: String {
        [organizationId, name, imageId, profile, planId, String(volumeSizeGb)].joined(separator: "\u{1F}")
    }
}
