import type { WorkspaceUnavailablePlan } from "@/api/workspacesApi";
import { Disclosure } from "@/core/components/Disclosure";

export function UnavailableWorkspacePlans({ plans }: { plans?: WorkspaceUnavailablePlan[] | null }) {
  if (!plans?.length) return null;
  return <Disclosure label={`Unavailable plans (${plans.length})`}>
    <ul className="space-y-3 text-sm">
      {plans.map(plan => <li key={plan.planId}>
        <p className="font-medium">{plan.planName} · {plan.providerAccountName} · {plan.region} · {plan.sku}</p>
        <p className="text-muted-foreground">{plan.reason}</p>
      </li>)}
    </ul>
  </Disclosure>;
}
