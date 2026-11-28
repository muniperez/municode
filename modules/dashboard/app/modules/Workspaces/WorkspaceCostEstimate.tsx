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
    <dl className="grid gap-x-4 gap-y-1 sm:grid-cols-[auto_minmax(0,1fr)]">
      <dt className="text-muted-foreground">VM rate</dt>
      <dd>{hourly ? `${hourly}/hour ${localOnly ? "while allocated, including stopped" : "while running"}` : "Not reported"}</dd>
      <dt className="text-muted-foreground">Storage</dt>
      <dd>{localOnly ? "Included in VM price · no separate storage charge" : storage ? `${storage}/month, even while the VM is stopped` : "Not reported"}</dd>
      <dt className="text-muted-foreground">Projected monthly total</dt>
      <dd className="font-medium">{total ? `${total} if the VM ${localOnly ? "is allocated" : "runs"} ${hoursPerMonth} hours this month` : "Not available"}</dd>
    </dl>
    <p className="text-xs text-muted-foreground">
      Estimate from your operator's current prices, for planning only. {localOnly
        ? "Compute billing continues while stopped until the VPS is permanently deleted; "
        : "You pay for the hours the VM actually runs; "}the estimate never blocks creating or starting a VM.
    </p>
  </div>;
}
