import {type SubmitEvent, useEffect, useState} from "react";
import {Link as RouterLink, useLocation, useNavigate} from "react-router";
import {
  Alert,
  Box,
  Button,
  Card,
  CardContent,
  CircularProgress,
  Stack,
  TextField,
  Typography,
} from "@mui/material";
import {createClient} from "@/api/client";
import {
  authAcceptInvitation,
  authAcceptPasswordReset,
  authGetInvitation,
  authGetPasswordReset,
} from "@/api/sdk.gen";
import MainNavBrand from "@/components/MainNav/MainNavBrand";
import {useAuth} from "@/hooks/useAuth";
import {useFormErrors} from "@/hooks/useFormErrors";
import {clearTokens} from "@/services/apiClient";
import {extractErrorMessage, isAppProblemDetails} from "@/utils/errorUtils";
import {parseJwtUser} from "@/utils/parseJwt";

const publicClient = createClient({
  baseUrl: window.location.origin,
  cache: "no-store",
  credentials: "omit",
  redirect: "error",
});
publicClient.interceptors.error.use((error, response) =>
  response && !isAppProblemDetails(error) ? String(response.status) : error,
);
const linkModes = {
  invitation: {
    title: "Принять приглашение",
    invalidMessage:
      "Ссылка недействительна или срок её действия истёк. Запросите новое приглашение у администратора.",
    submitLabel: "Задать пароль",
    successMessage: "Пароль установлен. Теперь можно войти.",
    signedInMessage:
      "Пароль установлен. Чтобы войти под новым логином, сначала выйдите из текущей учётной записи.",
    getInfo: authGetInvitation,
    accept: authAcceptInvitation,
  },
  passwordReset: {
    title: "Сброс пароля",
    invalidMessage:
      "Ссылка недействительна или срок её действия истёк. Запросите новую ссылку для сброса пароля у администратора.",
    submitLabel: "Сохранить новый пароль",
    successMessage: "Пароль изменён. Войдите с новым паролем.",
    signedInMessage:
      "Пароль изменён. Для входа с новым паролем сначала выйдите из текущей учётной записи.",
    getInfo: authGetPasswordReset,
    accept: authAcceptPasswordReset,
  },
};

function isInvalidLink(error: unknown) {
  return isAppProblemDetails(error) && error.errors.root?.some(({code}) => code === "tokenInvalid");
}

type LinkStatus =
  | {kind: "loading"}
  | {kind: "invalid"}
  | {kind: "error"; message: string}
  | {kind: "valid"; username: string};

type LinkMode = keyof typeof linkModes;

interface PasswordFormProps {
  mode: LinkMode;
  userId: string;
  token: string;
  onAccepted: () => void;
}

function PasswordForm({mode, userId, token, onAccepted}: PasswordFormProps) {
  const {getInfo, accept, invalidMessage, submitLabel} = linkModes[mode];
  const [status, setStatus] = useState<LinkStatus>({kind: "loading"});
  const [attempt, setAttempt] = useState(0);
  const [isSubmitting, setIsSubmitting] = useState(false);
  const {fieldErrors, rootError, setApiError, clearErrors} = useFormErrors<"password">();

  useEffect(() => {
    const controller = new AbortController();
    void getInfo({
      client: publicClient,
      body: {userId, token},
      signal: controller.signal,
    })
      .then(({data, error}) => {
        if (controller.signal.aborted) return;
        if (data) setStatus({kind: "valid", username: data.username});
        else if (isInvalidLink(error)) setStatus({kind: "invalid"});
        else setStatus({kind: "error", message: extractErrorMessage(error)});
      })
      .catch((error: unknown) => {
        if (!controller.signal.aborted)
          setStatus({kind: "error", message: extractErrorMessage(error)});
      });

    return () => controller.abort();
  }, [attempt, getInfo, userId, token]);

  const handleSubmit = async (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (isSubmitting) return;

    const password = new FormData(event.currentTarget).get("password");
    if (typeof password !== "string" || !password) return;

    clearErrors();
    setIsSubmitting(true);
    try {
      const {error, response} = await accept({
        client: publicClient,
        body: {userId, token, password},
      });
      if (response?.ok && !error) onAccepted();
      else if (isInvalidLink(error)) setStatus({kind: "invalid"});
      else setApiError(error);
    } catch (error) {
      setApiError(error);
    } finally {
      setIsSubmitting(false);
    }
  };

  switch (status.kind) {
    case "loading":
      return <CircularProgress size={28} sx={{alignSelf: "center"}} aria-label="Проверка ссылки" />;
    case "invalid":
      return <Alert severity="error">{invalidMessage}</Alert>;
    case "error":
      return (
        <Stack spacing={2}>
          <Alert severity="error">{status.message}</Alert>
          <Button
            onClick={() => {
              setStatus({kind: "loading"});
              setAttempt((value) => value + 1);
            }}
          >
            Повторить проверку
          </Button>
        </Stack>
      );
    case "valid":
      return (
        <Stack component="form" method="post" spacing={2.5} onSubmit={handleSubmit}>
          <TextField
            label="Логин"
            name="username"
            autoComplete="username"
            value={status.username}
            slotProps={{htmlInput: {readOnly: true}}}
            fullWidth
          />
          <TextField
            label="Новый пароль"
            name="password"
            type="password"
            autoComplete="new-password"
            required
            error={!!fieldErrors.password}
            helperText={fieldErrors.password}
            onChange={clearErrors}
            fullWidth
          />
          {rootError && <Alert severity="error">{rootError}</Alert>}
          <Button type="submit" variant="contained" loading={isSubmitting} fullWidth>
            {submitLabel}
          </Button>
        </Stack>
      );
  }
}

export default function InvitePage({mode = "invitation"}: {mode?: LinkMode}) {
  const {title, invalidMessage, successMessage, signedInMessage} = linkModes[mode];
  const {isAuthenticated} = useAuth();
  const {hash, pathname} = useLocation();
  const navigate = useNavigate();
  const [accepted, setAccepted] = useState(false);
  const fragment = new URLSearchParams(hash.slice(1));
  const userId = fragment.get("userId");
  const token = fragment.get("token");

  const onAccepted = () => {
    if (
      mode === "passwordReset" &&
      parseJwtUser({allowExpired: true})?.id.toLowerCase() === userId?.toLowerCase()
    ) {
      clearTokens();
    }
    if (window.location.pathname !== pathname || window.location.hash !== hash) return;
    setAccepted(true);
    void navigate(pathname, {replace: true});
  };

  return (
    <Box sx={{display: "grid", placeItems: "center", minHeight: "100dvh", p: 2}}>
      <Card sx={{width: "100%", maxWidth: 420}} elevation={3}>
        <CardContent sx={{p: {xs: 3, sm: 4}, "&:last-child": {pb: {xs: 3, sm: 4}}}}>
          <Stack spacing={2.5}>
            <Box sx={{alignSelf: "center"}}>
              <MainNavBrand typographyVariant="h5" iconFontSize={32} linked={false} />
            </Box>
            {accepted && !hash ? (
              <>
                <Alert severity="success">
                  {isAuthenticated ? signedInMessage : successMessage}
                </Alert>
                <Button
                  component={RouterLink}
                  to={isAuthenticated ? "/" : "/login"}
                  variant="contained"
                  replace
                >
                  {isAuthenticated ? "Вернуться в приложение" : "Перейти ко входу"}
                </Button>
              </>
            ) : (
              <>
                <Typography component="h1" variant="h6">
                  {title}
                </Typography>
                {userId && token ? (
                  <PasswordForm
                    key={hash}
                    mode={mode}
                    userId={userId}
                    token={token}
                    onAccepted={onAccepted}
                  />
                ) : (
                  <Alert severity="error">{invalidMessage}</Alert>
                )}
              </>
            )}
          </Stack>
        </CardContent>
      </Card>
    </Box>
  );
}
