import { useState, type FormEvent } from "react";
import { Link, useNavigate } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { recoveryErrorMessage, redeemRecoveryCode } from "../../api/recoveryApi";
import { RecoveryCodeNotice } from "./RecoveryCodeNotice";

export function RecoverAccountModule() {
  const [email, setEmail] = useState("");
  const [recoveryCode, setRecoveryCode] = useState("");
  const [password, setPassword] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [replacement, setReplacement] = useState<string | null>(null);
  const navigate = useNavigate();

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (busy) return;
    setBusy(true);
    setError(null);
    try {
      setReplacement(await redeemRecoveryCode({ email, recoveryCode, password }));
      setRecoveryCode("");
      setPassword("");
    } catch (failure) {
      setError(recoveryErrorMessage(failure));
    } finally {
      setBusy(false);
    }
  }

  return (
    <Card className="w-full max-w-md">
      <CardHeader>
        <CardTitle>Reset password</CardTitle>
        <CardDescription>
          {replacement ? "Your password was changed and other sessions were signed out." : "Use the recovery code you saved when your account was set up."}
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-4">
        {error ? <p role="alert" className="text-sm text-destructive">{error}</p> : null}
        {replacement ? (
          <RecoveryCodeNotice code={replacement} continueLabel="Continue to sign in"
            onContinue={() => navigate("/sign-in", { replace: true })} />
        ) : (
          <form className="space-y-4" onSubmit={(event) => void submit(event)} autoComplete="off">
            <div>
              <Label htmlFor="recover-email">Email</Label>
              <Input id="recover-email" type="email" autoComplete="username" maxLength={254} required disabled={busy}
                value={email} onChange={(event) => setEmail(event.target.value)} />
            </div>
            <div>
              <Label htmlFor="recover-code">Recovery code</Label>
              <Input id="recover-code" type="text" autoComplete="off" spellCheck={false} maxLength={64} required disabled={busy}
                className="font-mono" value={recoveryCode} onChange={(event) => setRecoveryCode(event.target.value)} />
            </div>
            <div>
              <Label htmlFor="recover-password">New password</Label>
              <Input id="recover-password" type="password" autoComplete="new-password" minLength={8} maxLength={1024} required
                disabled={busy} value={password} onChange={(event) => setPassword(event.target.value)} />
            </div>
            <Button type="submit" className="w-full" disabled={busy}>{busy ? "Resetting…" : "Reset password"}</Button>
          </form>
        )}
        {!replacement ? <Link className="block text-sm underline" to="/sign-in">Return to sign in</Link> : null}
        {!replacement ? (
          <p className="text-sm text-muted-foreground">No recovery code? Ask an organization owner or the host administrator for help.</p>
        ) : null}
      </CardContent>
    </Card>
  );
}
