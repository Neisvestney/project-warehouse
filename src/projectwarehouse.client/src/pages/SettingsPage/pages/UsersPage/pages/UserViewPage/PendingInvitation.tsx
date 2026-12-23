import {useState} from "react";
import {Alert, Button, Stack} from "@mui/material";
import {useQueryClient} from "@tanstack/react-query";
import {usersReissueInvitation} from "@/api/sdk.gen";
import {useModal} from "@/hooks/useModal";
import {extractErrorMessage} from "@/utils/errorUtils";
import {byOperation} from "@/utils/queryKeys";
import PasswordSetupLinkAlert, {type PasswordSetupLink} from "../../PasswordSetupLinkAlert";

interface PendingInvitationProps {
  userId: string;
  canReissue: boolean;
}

export default function PendingInvitation({userId, canReissue}: PendingInvitationProps) {
  const {showConfirm} = useModal();
  const queryClient = useQueryClient();
  const [invitation, setInvitation] = useState<PasswordSetupLink | null>(null);
  const [errorMessage, setErrorMessage] = useState<string | null>(null);
  const [isPending, setIsPending] = useState(false);

  const reissue = async () => {
    const confirmed = await showConfirm({
      title: "Выпустить новую ссылку?",
      message: "Предыдущая ссылка сразу перестанет действовать.",
      confirmText: "Выпустить ссылку",
      severity: "warning",
    });
    if (!confirmed) return;

    setInvitation(null);
    setErrorMessage(null);
    setIsPending(true);
    try {
      const {data} = await usersReissueInvitation({path: {id: userId}, throwOnError: true});
      setInvitation(data);
    } catch (error) {
      setErrorMessage(extractErrorMessage(error));
    } finally {
      setIsPending(false);
      void queryClient.invalidateQueries({
        queryKey: byOperation("usersGetById", {path: {id: userId}}),
      });
    }
  };

  return (
    <Stack spacing={1}>
      <Alert
        severity="info"
        action={
          canReissue && (
            <Button color="inherit" size="small" loading={isPending} onClick={reissue}>
              Выпустить новую ссылку
            </Button>
          )
        }
        sx={{flexWrap: "wrap", alignItems: "center", "& .MuiAlert-action": {py: 0}}}
      >
        Сотрудник ещё не задал пароль.
      </Alert>
      {canReissue && invitation && (
        <PasswordSetupLinkAlert link={invitation} onClose={() => setInvitation(null)} />
      )}
      {errorMessage && (
        <Alert severity="error" onClose={() => setErrorMessage(null)}>
          {errorMessage}
        </Alert>
      )}
    </Stack>
  );
}
