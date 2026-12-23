import {useState} from "react";
import {Link as RouterLink, useNavigate} from "react-router";
import {
  Alert,
  Box,
  Button,
  FormControl,
  FormControlLabel,
  FormLabel,
  IconButton,
  InputAdornment,
  Paper,
  Radio,
  RadioGroup,
  Stack,
  TextField,
} from "@mui/material";
import Visibility from "@mui/icons-material/Visibility";
import VisibilityOff from "@mui/icons-material/VisibilityOff";
import {Controller, useForm} from "react-hook-form";
import {useMutation, useQueryClient} from "@tanstack/react-query";
import {usersCreateMutation} from "@/api/@tanstack/react-query.gen";
import {usersInvite} from "@/api/sdk.gen";
import {useRhfApiErrors} from "@/hooks/useRhfApiErrors";
import {FormTextField} from "@/components/form/FormTextField";
import AppBreadcrumbs from "@/components/AppBreadcrumbs";
import PageTitle from "@/components/PageTitle.tsx";
import PageGenericHeader from "@/components/PageGenericHeader";
import {byOperation} from "@/utils/queryKeys";
import PasswordSetupLinkAlert, {type PasswordSetupLink} from "../../PasswordSetupLinkAlert";

type CreateFormValues = {
  username: string;
  password: string;
  email: string;
  firstName: string;
  lastName: string;
};

function UserCreatePage() {
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const [createMode, setCreateMode] = useState("invitation");
  const [showPassword, setShowPassword] = useState(false);
  const [invitation, setInvitation] = useState<PasswordSetupLink | null>(null);

  const form = useForm<CreateFormValues>({
    defaultValues: {username: "", password: "", email: "", firstName: "", lastName: ""},
  });
  const {setApiError} = useRhfApiErrors(form);

  const mutation = useMutation({
    ...usersCreateMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: (data) => navigate(`/settings/employees/${data.id}`),
    onError: setApiError,
  });

  const isPending = mutation.isPending || form.formState.isSubmitting;
  const createByInvitation = createMode === "invitation";

  const onSubmit = form.handleSubmit(async (values) => {
    const body = {
      username: values.username,
      email: values.email || null,
      firstName: values.firstName || null,
      lastName: values.lastName || null,
    };

    if (!createByInvitation) {
      mutation.mutate({body: {...body, password: values.password}});
      return;
    }

    try {
      const {data} = await usersInvite({body, throwOnError: true});
      setInvitation(data);
      form.reset();
      void queryClient.invalidateQueries({queryKey: byOperation("usersGetAll")});
    } catch (error) {
      setApiError(error);
    }
  });

  return (
    <Stack spacing={2}>
      <PageTitle title="Создать пользователя" />
      <AppBreadcrumbs
        path={[{name: "Сотрудники", link: "/settings/employees"}, {name: "Создать"}]}
      />
      <PageGenericHeader title="Создать пользователя" />
      {invitation ? (
        <Stack spacing={2}>
          <PasswordSetupLinkAlert link={invitation} />
          <Stack direction="row" spacing={1} sx={{justifyContent: "flex-end", flexWrap: "wrap"}}>
            <Button component={RouterLink} to="/settings/employees">
              К списку сотрудников
            </Button>
            <Button
              component={RouterLink}
              to={`/settings/employees/${invitation.userId}`}
              variant="contained"
            >
              Открыть карточку
            </Button>
          </Stack>
        </Stack>
      ) : (
        <Paper>
          <Box component="form" onSubmit={onSubmit} sx={{p: 3}}>
            <Stack spacing={2.5}>
              <FormControl disabled={isPending}>
                <FormLabel id="user-create-mode">Как сотрудник получит пароль</FormLabel>
                <RadioGroup
                  aria-labelledby="user-create-mode"
                  value={createMode}
                  onChange={(_, value) => {
                    setCreateMode(value);
                    setShowPassword(false);
                    form.resetField("password");
                    form.clearErrors("root");
                  }}
                >
                  <FormControlLabel
                    value="invitation"
                    control={<Radio />}
                    label="Сотрудник задаст пароль по ссылке"
                  />
                  <FormControlLabel
                    value="password"
                    control={<Radio />}
                    label="Задать пароль вручную"
                  />
                </RadioGroup>
              </FormControl>
              <FormTextField
                control={form.control}
                name="username"
                label="Логин"
                rules={{required: "Обязательное поле"}}
                autoComplete="username"
                autoFocus
                disabled={isPending}
                fullWidth
              />
              {!createByInvitation && (
                <Controller
                  control={form.control}
                  name="password"
                  rules={{required: "Обязательное поле"}}
                  render={({field, fieldState}) => (
                    <TextField
                      {...field}
                      label="Пароль"
                      type={showPassword ? "text" : "password"}
                      autoComplete="new-password"
                      disabled={isPending}
                      fullWidth
                      error={!!fieldState.error}
                      helperText={fieldState.error?.message}
                      slotProps={{
                        input: {
                          endAdornment: (
                            <InputAdornment position="end">
                              <IconButton
                                onClick={() => setShowPassword((v) => !v)}
                                edge="end"
                                aria-label={showPassword ? "Скрыть пароль" : "Показать пароль"}
                              >
                                {showPassword ? <VisibilityOff /> : <Visibility />}
                              </IconButton>
                            </InputAdornment>
                          ),
                        },
                      }}
                    />
                  )}
                />
              )}
              <FormTextField
                control={form.control}
                name="email"
                label="Email"
                type="email"
                autoComplete="email"
                disabled={isPending}
                fullWidth
              />
              <FormTextField
                control={form.control}
                name="firstName"
                label="Имя"
                autoComplete="given-name"
                disabled={isPending}
                fullWidth
              />
              <FormTextField
                control={form.control}
                name="lastName"
                label="Фамилия"
                autoComplete="family-name"
                disabled={isPending}
                fullWidth
              />
              {form.formState.errors.root && (
                <Alert severity="error">{form.formState.errors.root.message}</Alert>
              )}
              <Stack direction="row" spacing={1} sx={{justifyContent: "flex-end"}}>
                <Button onClick={() => navigate("/settings/employees")} disabled={isPending}>
                  Отмена
                </Button>
                <Button type="submit" variant="contained" loading={isPending}>
                  {createByInvitation ? "Создать приглашение" : "Создать"}
                </Button>
              </Stack>
            </Stack>
          </Box>
        </Paper>
      )}
    </Stack>
  );
}

export default UserCreatePage;
