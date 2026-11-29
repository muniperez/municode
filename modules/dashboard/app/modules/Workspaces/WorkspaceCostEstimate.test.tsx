import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, expect, it } from "vitest";
import { WorkspaceCostEstimate } from "./WorkspaceCostEstimate";

afterEach(cleanup);

it.each([
  { computeHourlyRate: undefined, monthlyStorage: undefined, localOnly: true },
  { computeHourlyRate: 0.05, monthlyStorage: undefined, localOnly: false },
])("reports missing prices as unavailable instead of treating them as zero", ({ computeHourlyRate, monthlyStorage, localOnly }) => {
  render(<WorkspaceCostEstimate computeHourlyRate={computeHourlyRate} monthlyStorage={monthlyStorage}
    currency="USD" localOnly={localOnly} />);

  const estimate = screen.getByRole("group", { name: "Projected monthly cost" });
  expect(estimate).toHaveTextContent("Estimated monthly total: Unavailable");
  expect(estimate).not.toHaveTextContent("$0.00");

  fireEvent.click(screen.getByRole("button", { name: "Cost details" }));
  expect(estimate).toHaveTextContent("Unavailable because one or more prices are missing");
  expect(estimate).toHaveTextContent("Ask your operator to review the missing workspace pricing.");
});
