import { useState } from "react";
import { Button } from "@/components/ui/button";

export function RecoveryCodeNotice({ code, continueLabel, onContinue }: {
  code: string;
  continueLabel: string;
  onContinue: () => void;
}) {
  const [saved, setSaved] = useState(false);
  const [copied, setCopied] = useState(false);

  async function copy() {
    try {
      await navigator.clipboard.writeText(code);
      setCopied(true);
    } catch {
      setCopied(false);
    }
  }

  function download() {
    const text = `Municode recovery code for ${window.location.origin}\n\n${code}\n\nUse it at ${window.location.origin}/recover to set a new password. It works once; a new code is shown after use.\n`;
    const url = URL.createObjectURL(new Blob([text], { type: "text/plain" }));
    const link = document.createElement("a");
    link.href = url;
    link.download = "municode-recovery-code.txt";
    link.click();
    URL.revokeObjectURL(url);
  }

  return (
    <section aria-labelledby="recovery-code-title" className="space-y-3 rounded-md border p-4">
      <h2 id="recovery-code-title" className="font-medium">Save your recovery code</h2>
      <p className="text-sm text-muted-foreground">
        If you forget your password, use this code to set a new one. It is shown only now and works once.
      </p>
      <p className="select-all rounded bg-muted px-3 py-2 text-center font-mono text-lg tracking-wider" data-testid="recovery-code">{code}</p>
      <div className="flex gap-2">
        <Button type="button" variant="outline" onClick={() => void copy()}>{copied ? "Copied" : "Copy"}</Button>
        <Button type="button" variant="outline" onClick={download}>Download</Button>
      </div>
      <label className="flex items-start gap-2 text-sm">
        <input type="checkbox" className="mt-1 accent-primary" checked={saved} onChange={(event) => setSaved(event.target.checked)} />
        <span>I saved my recovery code</span>
      </label>
      <Button type="button" disabled={!saved} onClick={onContinue}>{continueLabel}</Button>
    </section>
  );
}
