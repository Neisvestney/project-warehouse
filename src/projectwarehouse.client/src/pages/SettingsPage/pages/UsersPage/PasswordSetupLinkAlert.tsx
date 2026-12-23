import {Alert, Stack, Typography} from "@mui/material";
import CopyableText from "@/components/CopyableText";
import {INVITATION_PATH, PASSWORD_RESET_PATH} from "@/features/users/invitation";

export interface PasswordSetupLink {
  userId: string;
  token: string;
}

interface PasswordSetupLinkAlertProps {
  link: PasswordSetupLink;
  mode?: "invitation" | "passwordReset";
  onClose?: () => void;
}

export default function PasswordSetupLinkAlert({
  link,
  mode = "invitation",
  onClose,
}: PasswordSetupLinkAlertProps) {
  const isPasswordReset = mode === "passwordReset";
  const url = new URL(
    isPasswordReset ? PASSWORD_RESET_PATH : INVITATION_PATH,
    window.location.origin,
  );
  url.hash = new URLSearchParams({userId: link.userId, token: link.token}).toString();

  return (
    <Alert severity="success" onClose={onClose} sx={{"& .MuiAlert-message": {minWidth: 0}}}>
      <Stack spacing={0.5}>
        <Typography variant="body2">
          {isPasswordReset
            ? "Отправьте сотруднику одноразовую ссылку для сброса пароля. Она действует 24 часа."
            : "Отправьте сотруднику эту одноразовую ссылку. Она действует 24 часа."}
        </Typography>
        <CopyableText value={url.href} successMessage="Ссылка скопирована" />
      </Stack>
    </Alert>
  );
}
