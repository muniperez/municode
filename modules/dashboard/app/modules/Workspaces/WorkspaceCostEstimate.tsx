import { Disclosure } from "@/core/components/Disclosure";

export const hoursPerMonth = 720;

export function formatPrice(amount: number | null | undefined, currency: string | null | undefined) {
  if (typeof amount !== "number" || !Number.isFinite(amount)) return null;
  try {
    return new Intl.NumberFormat(undefined, {
      style: "currency", currency: currency || "USD", minimumFractionDigits: 2, maximumFractionDigits: amount > 0 && amount < 1 ? 4 : 2,
    }).format(amount);
  } catch {
    return `${amount.toFixed(2)} ${currency ?? ""}`.trim();
  }
}

type Props = {
  computeHourlyRate: number | null | undefined;
  monthlyStorage: number | null | undefined;
  currency: string | null | undefined;
  className?: string;
  localOnly?: boolean;
};

/** Informational projection only: the server never rejects creation or startup because of it. */
export function WorkspaceCostEstimate({ computeHourlyRate, monthlyStorage, currency, className, localOnly = false }: Props) {
  const hourly = formatPrice(computeHourlyRate, currency);
  const compute = typeof computeHourlyRate === "number" ? computeHourlyRate * hoursPerMonth : null;
  const storage = formatPrice(localOnly ? 0 : monthlyStorage, currency);
  const total = compute !== null && (localOnly || typeof monthlyStorage === "number") ? formatPrice(compute + (localOnly ? 0 : monthlyStorage!), currency) : null;
  return <div role="group" aria-label="Projected monthly cost" className={className ?? "space-y-2 text-sm"}>
    <p className="font-medium">
      Estimated monthly total: {total ?? "Unavailable"}
      {total && <> <span className="font-normal text-muted-foreground">
        if the VM {localOnly ? "is allocated" : "runs"} for a full month
      </span></>}
    </p>
    <Disclosure label="Cost details" contentClassName="px-0">
      <dl className="grid gap-x-4 gap-y-1 text-sm sm:grid-cols-[auto_minmax(0,1fr)]">
        <dt className="text-muted-foreground">VM rate</dt>
        <dd>{hourly ? `${hourly}/hour` : "Unavailable"}</dd>
        <dt className="text-muted-foreground">Storage</dt>
        <dd>{localOnly ? "Included in VM price · no separate storage charge" : storage ? `${storage}/month` : "Unavailable"}</dd>
        <dt className="text-muted-foreground">Monthly projection</dt>
        <dd>{total ? `${total} for ${hoursPerMonth} hours` : "Unavailable because one or more prices are missing"}</dd>
      </dl>
      <p className="mt-2 text-xs text-muted-foreground">
        The projection uses a 720-hour month and your operator's listed prices; external storage is charged separately.
        It is for planning only and never blocks creating or starting a VM.
        {total === null && " Ask your operator to review the missing workspace pricing."}
      </p>
    </Disclosure>
  </div>;
}
