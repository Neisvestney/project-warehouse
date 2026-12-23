import PageLoader from "@/components/PageLoader";
import {useCallback, useState} from "react";
import {Link as RouterLink, useParams} from "react-router";
import {Alert, Box, Button, Chip, Paper, Stack, Tooltip} from "@mui/material";
import EditIcon from "@mui/icons-material/Edit";
import {getPermissionLabel} from "@/utils/permissionLabels";
import LockResetIcon from "@mui/icons-material/LockReset";
import LinkIcon from "@mui/icons-material/Link";
import DeleteIcon from "@mui/icons-material/Delete";
import {useQuery, useQueryClient} from "@tanstack/react-query";
import {byOperation} from "@/utils/queryKeys";
import {useStaleData} from "@/hooks/useStaleData";
import {usersGetByIdOptions} from "@/api/@tanstack/react-query.gen";
import {usersCreatePasswordResetLink} from "@/api/sdk.gen";
import {extractErrorMessage, isNotFoundError} from "@/utils/errorUtils";
import AppBreadcrumbs from "@/components/AppBreadcrumbs";
import PageTitle from "@/components/PageTitle.tsx";
import PageGenericHeader from "@/components/PageGenericHeader";
import ViewableUserAvatar from "@/components/ViewableUserAvatar";
import NotFound from "@/components/NotFound";
import QueryError from "@/components/QueryError";
import ChangePasswordDialog from "./ChangePasswordDialog";
import DeleteUserDialog from "./DeleteUserDialog";
import PendingInvitation from "./PendingInvitation";
import PasswordSetupLinkAlert, {type PasswordSetupLink} from "../../PasswordSetupLinkAlert";
import InfoRow from "@/components/InfoRow.tsx";
import LoadingOverlay from "@/components/LoadingOverlay";
import {useHasPermission} from "@/hooks/usePermission.ts";
import {useModal} from "@/hooks/useModal";

function UserViewPage() {
  const {id} = useParams<{id: string}>();
  return id ? <UserDetails key={id} id={id} /> : <NotFound />;
}

function UserDetails({id}: {id: string}) {
  const queryClient = useQueryClient();
  const {showConfirm} = useModal();
  const [changePasswordOpen, setChangePasswordOpen] = useState(false);
  const [deleteOpen, setDeleteOpen] = useState(false);
  const [resetLink, setResetLink] = useState<PasswordSetupLink | null>(null);
  const [resetLinkError, setResetLinkError] = useState<string | null>(null);
  const [creatingResetLink, setCreatingResetLink] = useState(false);

  const hasDeleteUserPermission = useHasPermission("users.delete");
  const hasChangeUserPasswordPermission = useHasPermission("users.reset_password");
  const hasEditUserPermission = useHasPermission("users.reset_password");

  const {
    data: user,
    isLoading,
    isFetching,
    isError,
    isRefetchError,
    error,
    dataUpdatedAt,
  } = useQuery({
    ...usersGetByIdOptions({path: {id}}),
    meta: {suppressGlobalError: true, suppressGlobalNotFound: true},
  });

  // Read-only, so there is nothing to lose: the warning never becomes a banner, the data just reloads.
  const refreshUser = useCallback(() => {
    void queryClient.invalidateQueries({queryKey: byOperation("usersGetById", {path: {id}})});
  }, [queryClient, id]);

  const {showLoadingOverlay} = useStaleData("user", id, {
    dataUpdatedAt,
    isFetching,
    isLoading,
    onRefresh: refreshUser,
  });

  if (isLoading) return <PageLoader inline />;

  if (isError && !isRefetchError)
    return isNotFoundError(error) ? <NotFound /> : <QueryError error={error} />;
  if (!user) return <NotFound />;

  const canResetPassword = hasChangeUserPasswordPermission && !user.isInvitationPending;

  const createResetLink = async () => {
    const {pathname} = window.location;
    setCreatingResetLink(true);
    try {
      const confirmed = await showConfirm({
        title: "Выпустить ссылку для сброса пароля?",
        message:
          "Если вы уже выпускали ссылку для этого сотрудника, она сразу перестанет действовать. Когда сотрудник сохранит новый пароль, его сеансы завершатся.",
        confirmText: "Выпустить ссылку",
        severity: "warning",
      });
      if (!confirmed || window.location.pathname !== pathname) return;

      setResetLink(null);
      setResetLinkError(null);
      const {data} = await usersCreatePasswordResetLink({path: {id}, throwOnError: true});
      setResetLink(data);
    } catch (error) {
      setResetLinkError(extractErrorMessage(error));
    } finally {
      setCreatingResetLink(false);
    }
  };

  return (
    <Box sx={{position: "relative"}}>
      <LoadingOverlay open={showLoadingOverlay} alignTop />
      <Stack spacing={2}>
        <PageTitle title={user.username} />
        <AppBreadcrumbs
          path={[
            {name: "Сотрудники", link: "/settings/employees"},
            {name: user.username},
            {name: "Просмотр"},
          ]}
          viewersOf={{entityType: "user", entityId: id}}
        />
        <PageGenericHeader
          title={user.username}
          actions={
            <>
              {hasEditUserPermission && (
                <Button
                  variant="outlined"
                  startIcon={<EditIcon />}
                  component={RouterLink}
                  to={`/settings/employees/${id}/edit`}
                >
                  Редактировать
                </Button>
              )}
              {canResetPassword && (
                <>
                  <Button
                    variant="outlined"
                    startIcon={<LockResetIcon />}
                    onClick={() => setChangePasswordOpen(true)}
                  >
                    Сменить пароль
                  </Button>
                  <Button
                    variant="outlined"
                    startIcon={<LinkIcon />}
                    loading={creatingResetLink}
                    onClick={createResetLink}
                  >
                    Ссылка для сброса пароля
                  </Button>
                </>
              )}
              {hasDeleteUserPermission && (
                <Button
                  variant="outlined"
                  color="error"
                  startIcon={<DeleteIcon />}
                  onClick={() => setDeleteOpen(true)}
                >
                  Удалить
                </Button>
              )}
            </>
          }
        />

        {canResetPassword && resetLink && (
          <PasswordSetupLinkAlert
            link={resetLink}
            mode="passwordReset"
            onClose={() => setResetLink(null)}
          />
        )}
        {canResetPassword && resetLinkError && (
          <Alert severity="error" onClose={() => setResetLinkError(null)}>
            {resetLinkError}
          </Alert>
        )}
        {user.isInvitationPending && (
          <PendingInvitation
            key={user.id}
            userId={user.id}
            canReissue={hasChangeUserPasswordPermission}
          />
        )}

        <Paper>
          <Stack
            direction={{xs: "column", sm: "row"}}
            spacing={3}
            sx={{p: 3, alignItems: {xs: "center", sm: "flex-start"}}}
          >
            <ViewableUserAvatar
              userId={user.id}
              name={user.firstName ?? user.username}
              avatar={user.avatar}
            />
            <Stack spacing={1.5} sx={{flexGrow: 1, minWidth: 0, alignSelf: "stretch"}}>
              <InfoRow label="Email" value={user.email ?? "—"} />
              <InfoRow label="Имя" value={user.firstName ?? "—"} />
              <InfoRow label="Фамилия" value={user.lastName ?? "—"} />
              <InfoRow
                label="Роли"
                value={
                  user.roles.length > 0 ? (
                    <Stack direction="row" sx={{flexWrap: "wrap", gap: 0.5}}>
                      {user.roles.map((role) => (
                        <Chip key={role.id} label={role.name} size="small" />
                      ))}
                    </Stack>
                  ) : (
                    "—"
                  )
                }
              />
              <InfoRow
                label="Прямые права"
                value={
                  user.directPermissions.length > 0 ? (
                    <Stack direction="row" sx={{flexWrap: "wrap", gap: 0.5}}>
                      {user.directPermissions.map((p) => (
                        <Tooltip key={p} title={p} arrow>
                          <Chip label={getPermissionLabel(p)} size="small" />
                        </Tooltip>
                      ))}
                    </Stack>
                  ) : (
                    "—"
                  )
                }
              />
              <InfoRow
                label="Склады"
                value={
                  user.assignedWarehouses.length > 0 ? (
                    <Stack direction="row" sx={{flexWrap: "wrap", gap: 0.5}}>
                      {user.assignedWarehouses.map((w) => (
                        <Chip key={w.id} label={w.name} size="small" />
                      ))}
                    </Stack>
                  ) : (
                    "—"
                  )
                }
              />
            </Stack>
          </Stack>
        </Paper>

        <ChangePasswordDialog
          open={changePasswordOpen}
          userId={id}
          onClose={() => setChangePasswordOpen(false)}
        />
        <DeleteUserDialog
          open={deleteOpen}
          userId={id}
          username={user.username}
          onClose={() => setDeleteOpen(false)}
        />
      </Stack>
    </Box>
  );
}

export default UserViewPage;
