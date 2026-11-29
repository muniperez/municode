import { Button } from "@/components/ui/button";
import { useAuth } from "./AuthProvider";
import { Link } from "react-router-dom";

export function AccountStatus() {
  const { status, profileError, refreshSession } = useAuth();
  const unavailable = status === "unavailable";
  return (
    <div className="flex min-h-screen flex-col items-center justify-center gap-4 px-6 text-center">
      <p role="status">{status === "initializing" ? "Checking account status…" :
        status === "setup_required" ? "First operator setup is required." :
        status === "setup_blocked" ? "Setup is blocked. Contact the host administrator." :
        profileError ?? "Account service is unavailable."}</p>
      {unavailable ? <Button onClick={() => void refreshSession()}>Retry account status</Button> : null}
      {status === "setup_required" ? <Link className="underline" to="/setup">Complete first operator setup</Link> : null}
      {status === "setup_blocked" ? (
        <details className="max-w-md text-sm">
          <summary className="cursor-pointer">Setup details</summary>
          <p className="mt-2">The host administrator must reconcile installation state. Do not retry sign-in or create a replacement installation.</p>
        </details>
      ) : null}
    </div>
  );
}
